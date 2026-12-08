//! The `file` provider: one file per secret under a directory.

use std::io::ErrorKind;
use std::path::{Component, Path, PathBuf};
use std::sync::Arc;

use tokio::io::AsyncReadExt;

use crate::{BoxFuture, Config, Error, GetOptions, Kind, Secret, Store};

/// Maps a secret's name to its file's path under the directory.
pub type FileFor = Arc<dyn Fn(&str) -> String + Send + Sync>;

/// A store that reads `<dir>/<file_for(name)>`, or `<dir>/<name>` without
/// `file_for`. Every read is afresh, so a mounted Kubernetes Secret's updates are
/// seen. A name, or a mapped path, that leads outside `dir`, symlinks included,
/// or that holds a NUL byte, is `not_found`. A `dir` that cannot be opened as a
/// directory is `unavailable`; a file that may not be read is `denied`.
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

impl Store for File {
    fn get<'a>(&'a self, name: &'a str, _: GetOptions) -> BoxFuture<'a, Result<Secret, Error>> {
        Box::pin(async move {
            let not_found = || Error::new(Kind::NotFound, format!("no secret {name:?}"));
            let file = match &self.file_for {
                Some(file_for) => file_for(name),
                None => name.to_owned(),
            };
            // A path that leads outside dir is refused by name, before any file is touched.
            let file = beneath(&file).ok_or_else(not_found)?;
            let unreachable = || Error::new(Kind::Unavailable, "cannot open the directory");
            let root = tokio::fs::canonicalize(&self.dir)
                .await
                .map_err(|e| unreachable().with_source(e))?;
            if !tokio::fs::metadata(&root).await.is_ok_and(|m| m.is_dir()) {
                return Err(unreachable());
            }
            let read = async {
                let path = root.join(file);
                if !tokio::fs::canonicalize(&path).await?.starts_with(&root) {
                    return Err(ErrorKind::NotFound.into());
                }
                let mut f = tokio::fs::File::open(&path).await?;
                // The check and the open are two steps, so on Linux the opened file is checked too: a directory swapped for a link between them cannot lead the read outside dir.
                // shortcut: elsewhere a directory swapped for a link between them is followed; upgrade if dir may be written by an attacker there.
                #[cfg(target_os = "linux")]
                {
                    use std::os::fd::AsRawFd;
                    let at = format!("/proc/self/fd/{}", f.as_raw_fd());
                    if !tokio::fs::read_link(at).await?.starts_with(&root) {
                        return Err(ErrorKind::NotFound.into());
                    }
                }
                let mut value = Vec::new();
                f.read_to_end(&mut value).await?;
                Ok::<_, std::io::Error>(value)
            };
            match read.await {
                Ok(value) => Ok(Secret::new(value)),
                Err(e) => Err(match e.kind() {
                    ErrorKind::NotFound | ErrorKind::NotADirectory | ErrorKind::IsADirectory => {
                        not_found()
                    }
                    ErrorKind::PermissionDenied => {
                        Error::new(Kind::Denied, format!("no permission to read {name:?}"))
                            .with_source(e)
                    }
                    _ => Error::new(Kind::Unavailable, format!("cannot read {name:?}"))
                        .with_source(e),
                }),
            }
        })
    }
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
