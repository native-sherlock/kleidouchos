//! The `file` provider: one file per secret under a directory.

use std::fs;
use std::hash::{BuildHasher, RandomState};
use std::io::{self, ErrorKind, Write};
use std::path::{Component, Path, PathBuf};
use std::sync::Arc;

use tokio::io::AsyncReadExt;

use crate::{BoxFuture, CallOptions, Config, Error, GetOptions, Kind, Secret, Store, Version};

/// Maps a secret's name to its file's path under the directory.
pub type FileFor = Arc<dyn Fn(&str) -> String + Send + Sync>;

/// A store that reads `<dir>/<file_for(name)>`, or `<dir>/<name>` without
/// `file_for`. Every read is afresh, so a mounted Kubernetes Secret's updates are
/// seen. A name, or a mapped path, that leads outside `dir`, symlinks included,
/// or that holds a NUL byte, is `not_found`. A `dir` that cannot be opened as a
/// directory is `unavailable`; a file that may not be read is `denied`.
///
/// `set` writes a new file, `0600`, whose name begins with `..`, then renames it
/// into place, and makes the folders it needs, `0700`; a folder that may not be
/// written is `denied`. `delete` removes the file and leaves its folders. `list`
/// gives every regular file under `dir`, and a symlink to one inside it, leaving
/// out entries whose name begins with `..`; with `file_for`, it is `unsupported`.
/// A file keeps one value, so a read of [`Version::Previous`] is `unsupported`.
pub fn new(dir: impl Into<PathBuf>, file_for: Option<FileFor>) -> Box<dyn Store> {
    Box::new(File {
        dir: dir.into(),
        file_for,
    })
}

/// The setting `dir` is required; `fileFor`, given in code as a [`FileFor`], is optional.
pub(crate) fn from_config(config: &Config) -> Result<Box<dyn Store>, Error> {
    let dir = config
        .string("dir")?
        .filter(|d| !d.is_empty())
        .ok_or_else(|| Error::new(Kind::InvalidConfig, r#"missing setting "dir""#))?;
    let file_for = config.code::<FileFor>("fileFor")?.cloned();
    Ok(new(dir, file_for))
}

struct File {
    dir: PathBuf,
    file_for: Option<FileFor>,
}

impl File {
    /// The path `name` maps to beneath dir. One that leads outside dir is refused by
    /// name, before any file is touched.
    fn file(&self, name: &str) -> Result<PathBuf, Error> {
        let file = match &self.file_for {
            Some(file_for) => file_for(name),
            None => name.to_owned(),
        };
        beneath(&file).ok_or_else(|| not_found(name))
    }

    /// dir's real path; `unavailable` when it cannot be opened as a directory.
    async fn root(&self) -> Result<PathBuf, Error> {
        let unreachable = || Error::new(Kind::Unavailable, "cannot open the directory");
        let root = tokio::fs::canonicalize(&self.dir)
            .await
            .map_err(|e| unreachable().with_source(e))?;
        if !tokio::fs::metadata(&root).await.is_ok_and(|m| m.is_dir()) {
            return Err(unreachable());
        }
        Ok(root)
    }
}

impl Store for File {
    fn get<'a>(
        &'a self,
        name: &'a str,
        options: GetOptions,
    ) -> BoxFuture<'a, Result<Secret, Error>> {
        // This store is public without the core around it, which would answer this.
        if options.version == Version::Previous {
            return crate::unsupported("previous");
        }
        Box::pin(async move {
            let file = self.file(name)?;
            let root = self.root().await?;
            let read = async {
                let path = root.join(file);
                if !tokio::fs::canonicalize(&path).await?.starts_with(&root) {
                    return Err(ErrorKind::NotFound.into());
                }
                let mut f = tokio::fs::File::open(&path).await?;
                // The check and the open are two steps, so on Linux the opened file is checked too: a directory swapped for a link between them cannot lead the read outside dir.
                // shortcut: elsewhere a directory swapped for a link between them is followed; upgrade if dir may be written by an attacker there.
                #[cfg(target_os = "linux")]
                if !tokio::fs::read_link(opened(&f)).await?.starts_with(&root) {
                    return Err(ErrorKind::NotFound.into());
                }
                let mut value = Vec::new();
                f.read_to_end(&mut value).await?;
                Ok::<_, io::Error>(value)
            };
            read.await
                .map(Secret::new)
                .map_err(|e| failed(name, "read", e))
        })
    }

    fn set<'a>(
        &'a self,
        name: &'a str,
        value: &'a [u8],
        _: CallOptions,
    ) -> BoxFuture<'a, Result<(), Error>> {
        Box::pin(async move {
            let file = self.file(name)?;
            let root = self.root().await?;
            let value = value.to_vec();
            let written = blocking(move || write(&root, &file, &value)).await?;
            done(name, "write", written)
        })
    }

    fn delete<'a>(&'a self, name: &'a str, _: CallOptions) -> BoxFuture<'a, Result<(), Error>> {
        Box::pin(async move {
            let file = self.file(name)?;
            let root = self.root().await?;
            let removed = blocking(move || remove(&root, &file)).await?;
            done(name, "delete", removed)
        })
    }

    fn list<'a>(&'a self, _: &'a str, _: CallOptions) -> BoxFuture<'a, Result<Vec<String>, Error>> {
        Box::pin(async move {
            if self.file_for.is_some() {
                let message =
                    "a store with fileFor cannot list, as a path cannot be turned back into a name";
                return Err(Error::new(Kind::Unsupported, message));
            }
            let root = self.root().await?;
            let listed = blocking(move || {
                let mut names = Vec::new();
                let top = Folder::open(&root, &root)?.ok_or(ErrorKind::NotFound)?;
                walk(&top, &root, "", &mut names).map(|()| names)
            });
            listed.await?.map_err(|e| {
                let kind = match e.kind() {
                    ErrorKind::PermissionDenied => Kind::Denied,
                    _ => Kind::Unavailable,
                };
                Error::new(kind, "cannot list the directory").with_source(e)
            })
        })
    }
}

fn not_found(name: &str) -> Error {
    Error::new(Kind::NotFound, format!("no secret {name:?}"))
}

/// The error of a read, write or delete of `name` that failed.
fn failed(name: &str, doing: &str, e: io::Error) -> Error {
    match e.kind() {
        ErrorKind::NotFound | ErrorKind::NotADirectory | ErrorKind::IsADirectory => not_found(name),
        ErrorKind::PermissionDenied | ErrorKind::ReadOnlyFilesystem => {
            Error::new(Kind::Denied, format!("no permission to {doing} {name:?}")).with_source(e)
        }
        _ => Error::new(Kind::Unavailable, format!("cannot {doing} {name:?}")).with_source(e),
    }
}

/// Ends a write or a delete, whose false is a path that leads outside dir.
fn done(name: &str, doing: &str, result: io::Result<bool>) -> Result<(), Error> {
    match result {
        Ok(true) => Ok(()),
        Ok(false) => Err(not_found(name)),
        Err(e) => Err(failed(name, doing, e)),
    }
}

/// Runs `f` on a thread that may block. Once started, it runs to its end even if
/// the call is dropped, so a write is never left half done.
async fn blocking<T: Send + 'static>(f: impl FnOnce() -> T + Send + 'static) -> Result<T, Error> {
    tokio::task::spawn_blocking(f)
        .await
        .map_err(|e| Error::new(Kind::Unavailable, "the file system call failed").with_source(e))
}

/// The path that names the file `f` has open, wherever it now is.
#[cfg(target_os = "linux")]
fn opened(f: &impl std::os::fd::AsRawFd) -> PathBuf {
    PathBuf::from(format!("/proc/self/fd/{}", f.as_raw_fd()))
}

/// A folder inside dir, checked, and the path to reach what is in it.
struct Folder {
    path: PathBuf,
    /// On Linux the folder is held open and reached through `/proc/self/fd`, which
    /// names the opened folder itself, not a path looked up again: a folder on the
    /// way swapped for a link afterwards cannot move what is reached through it.
    #[cfg(target_os = "linux")]
    _open: fs::File,
}

impl Folder {
    /// Opens `path` as a folder; None when it leads outside `root`.
    fn open(path: &Path, root: &Path) -> io::Result<Option<Folder>> {
        // Checked before it is opened too, as opening a device outside dir can act on it.
        let real = fs::canonicalize(path)?;
        if !real.starts_with(root) {
            return Ok(None);
        }
        if !real.is_dir() {
            return Err(ErrorKind::NotADirectory.into());
        }
        // shortcut: elsewhere a folder swapped for a link after this check is followed; upgrade if dir may be written by an attacker there.
        #[cfg(not(target_os = "linux"))]
        return Ok(Some(Folder { path: real }));
        #[cfg(target_os = "linux")]
        {
            let f = fs::File::open(path)?;
            let at = opened(&f);
            if !fs::read_link(&at)?.starts_with(root) {
                return Ok(None);
            }
            if !f.metadata()?.is_dir() {
                return Err(ErrorKind::NotADirectory.into());
            }
            Ok(Some(Folder { path: at, _open: f }))
        }
    }
}

/// The folder `file` is in, reached from `root` one part at a time, each checked to
/// be inside it; None when one leads outside. With `make`, a missing folder is made.
fn folder(root: &Path, file: &Path, make: bool) -> io::Result<Option<Folder>> {
    let Some(mut folder) = Folder::open(root, root)? else {
        return Ok(None);
    };
    for part in file.parent().into_iter().flatten() {
        let path = folder.path.join(part);
        let next = match Folder::open(&path, root) {
            Err(e) if make && e.kind() == ErrorKind::NotFound => {
                let mut builder = fs::DirBuilder::new();
                #[cfg(unix)]
                std::os::unix::fs::DirBuilderExt::mode(&mut builder, 0o700);
                // mkdir makes nothing through a link, even one that leads nowhere.
                match builder.create(&path) {
                    Err(e) if e.kind() != ErrorKind::AlreadyExists => return Err(e),
                    _ => Folder::open(&path, root),
                }
            }
            next => next,
        };
        let Some(next) = next? else {
            return Ok(None);
        };
        folder = next;
    }
    Ok(Some(folder))
}

/// Whether `path` is a symlink that leads outside `root`. Its targets, a dangling
/// link's included, are followed by hand as far as they go, up to 40 links. rename
/// and unlink act on a link itself, so this only refuses the name, as a read does.
fn leads_outside(path: &Path, root: &Path) -> bool {
    let mut at = path.to_path_buf();
    for hops in 0..40 {
        if let Ok(real) = fs::canonicalize(&at) {
            return !real.starts_with(root);
        }
        let Ok(target) = fs::read_link(&at) else {
            // Not there: a missing entry passes, a dangling link's target is checked where it would be.
            return hops > 0 && !at.starts_with(root);
        };
        let folder = at.parent().unwrap_or(Path::new("/"));
        let folder = fs::canonicalize(folder).unwrap_or_else(|_| folder.to_owned());
        // `.` and `..` taken out by name, as the place may not exist.
        at = PathBuf::new();
        for c in folder.join(target).components() {
            match c {
                Component::CurDir => {}
                Component::ParentDir => {
                    at.pop();
                }
                c => at.push(c),
            }
        }
    }
    true
}

/// Writes `value` to `file` beneath `root`; false when the path leads outside it.
fn write(root: &Path, file: &Path, value: &[u8]) -> io::Result<bool> {
    let Some(folder) = folder(root, file, true)? else {
        return Ok(false);
    };
    let target = folder
        .path
        .join(file.file_name().expect("beneath gives a last part"));
    if leads_outside(&target, root) {
        return Ok(false);
    }
    // Its name begins with .., as names list leaves out do.
    let random = RandomState::new().hash_one(());
    let temp = folder.path.join(format!("..kleidouchos-{random:016x}"));
    let mut options = fs::OpenOptions::new();
    options.write(true).create_new(true);
    #[cfg(unix)]
    std::os::unix::fs::OpenOptionsExt::mode(&mut options, 0o600);
    let mut f = options.open(&temp)?;
    // Checked where it really is before a byte goes in: its folder may have moved since.
    #[cfg(target_os = "linux")]
    if !fs::read_link(opened(&f)).is_ok_and(|real| real.starts_with(root)) {
        drop(f);
        let _ = fs::remove_file(&temp);
        return Ok(false);
    }
    let written = f.write_all(value).and_then(|()| f.sync_all());
    drop(f);
    let renamed = written.and_then(|()| fs::rename(&temp, &target));
    if renamed.is_err() {
        let _ = fs::remove_file(&temp);
    }
    renamed.map(|()| true)
}

/// Removes `file` beneath `root`, if it is there; false when the path leads outside it.
fn remove(root: &Path, file: &Path) -> io::Result<bool> {
    let absent = |e: &io::Error| matches!(e.kind(), ErrorKind::NotFound | ErrorKind::NotADirectory);
    let folder = match folder(root, file, false) {
        Ok(Some(folder)) => folder,
        Ok(None) => return Ok(false),
        Err(e) if absent(&e) => return Ok(true),
        Err(e) => return Err(e),
    };
    let target = folder
        .path
        .join(file.file_name().expect("beneath gives a last part"));
    if leads_outside(&target, root) {
        return Ok(false);
    }
    match fs::remove_file(&target) {
        // A folder is left. Its unlink fails with EISDIR on Linux but EPERM on macOS, so it is asked.
        Err(_) if fs::symlink_metadata(&target).is_ok_and(|m| m.is_dir()) => Ok(true),
        Err(e) if absent(&e) => Ok(true),
        removed => removed.map(|()| true),
    }
}

/// Adds to `names` every regular file in `folder` and the folders under it, and
/// every symlink to one inside `root`, as `prefix` and its path from `folder`.
fn walk(folder: &Folder, root: &Path, prefix: &str, names: &mut Vec<String>) -> io::Result<()> {
    for entry in fs::read_dir(&folder.path)? {
        let entry = entry?;
        let part = entry.file_name();
        // A name is text. Kubernetes' own entries, and writes not yet in place, begin with ..
        let Some(part) = part.to_str().filter(|p| !p.starts_with("..")) else {
            continue;
        };
        let name = format!("{prefix}{part}");
        let kind = entry.file_type()?;
        if kind.is_dir() {
            if let Some(sub) = Folder::open(&entry.path(), root)? {
                walk(&sub, root, &format!("{name}/"), names)?;
            }
        } else if kind.is_file()
            || kind.is_symlink()
                && fs::canonicalize(entry.path())
                    .is_ok_and(|real| real.starts_with(root) && real.is_file())
        {
            names.push(name);
        }
    }
    Ok(())
}

/// `file` cleaned of `.` and `..` by name alone, as a path beneath the directory;
/// None when it is absolute, leads outside, is the directory itself, or holds a NUL
/// byte, which no path can.
fn beneath(file: &str) -> Option<PathBuf> {
    if file.contains('\0') {
        return None;
    }
    let mut out = PathBuf::new();
    for c in Path::new(file).components() {
        match c {
            Component::Normal(part) => out.push(part),
            Component::CurDir => {}
            Component::ParentDir if out.pop() => {}
            Component::ParentDir | Component::RootDir | Component::Prefix(_) => return None,
        }
    }
    (!out.as_os_str().is_empty()).then_some(out)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[tokio::test]
    async fn the_store_new_gives_answers_unsupported_for_previous() {
        let store = new("/kleidouchos-no-such-directory", None);
        let previous = GetOptions {
            version: Version::Previous,
            ..Default::default()
        };
        let err = store.get("myapp/db", previous).await.unwrap_err();
        assert_eq!(err.kind(), Some(Kind::Unsupported), "{err}");
    }
}
