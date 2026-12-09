//! What the conformance cases cannot check through the `file` provider.

#![cfg(target_os = "linux")]

use std::path::Path;
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};
use std::{fs, thread};

use kleidouchos::{CallOptions, GetOptions, Kind, file};

// A directory swapped for a link between the check and the read must not lead the read outside dir.
#[tokio::test]
async fn a_directory_swapped_for_a_link_while_reading_never_reads_outside_dir() {
    let root = Path::new(env!("CARGO_TARGET_TMPDIR")).join("file-swapped-link");
    let _ = fs::remove_dir_all(&root);
    let dir = root.join("dir");
    fs::create_dir_all(dir.join("sub")).unwrap();
    fs::create_dir_all(root.join("outside")).unwrap();
    fs::write(dir.join("sub/x"), "in").unwrap();
    fs::write(root.join("outside/x"), "out").unwrap();
    std::os::unix::fs::symlink("../outside", dir.join("link")).unwrap();
    let stop = Arc::new(AtomicBool::new(false));
    let flipper = thread::spawn({
        let (dir, stop) = (dir.clone(), stop.clone());
        move || {
            // sub is a directory inside dir, then a link to a directory outside it, and so on.
            let swap = [
                ("sub", "held"),
                ("link", "sub"),
                ("sub", "link"),
                ("held", "sub"),
            ];
            while !stop.load(Ordering::Relaxed) {
                for (from, to) in swap {
                    fs::rename(dir.join(from), dir.join(to)).unwrap();
                }
            }
        }
    });
    let store = file::new(&dir, None);
    let mut outside = 0;
    for _ in 0..2000 {
        match store.get("sub/x", GetOptions::default()).await {
            Ok(secret) => outside += usize::from(secret.bytes() == b"out"),
            Err(e) => assert_eq!(e.kind(), Some(Kind::NotFound), "{e}"),
        }
    }
    stop.store(true, Ordering::Relaxed);
    flipper.join().unwrap();
    assert_eq!(outside, 0, "reads that returned the file outside dir");
}

// A folder swapped for a link between the checks and the write must not lead a write or a delete outside dir.
#[tokio::test]
async fn a_folder_swapped_for_a_link_while_writing_never_writes_outside_dir() {
    let root = Path::new(env!("CARGO_TARGET_TMPDIR")).join("file-swapped-link-write");
    let _ = fs::remove_dir_all(&root);
    let dir = root.join("dir");
    fs::create_dir_all(dir.join("sub")).unwrap();
    fs::create_dir_all(root.join("outside")).unwrap();
    fs::write(root.join("outside/x"), "out").unwrap();
    let stop = Arc::new(AtomicBool::new(false));
    let flipper = thread::spawn({
        let (dir, stop) = (dir.clone(), stop.clone());
        move || {
            // sub is a folder inside dir, then a link to one outside it, and so on. A
            // write may make sub while it is missing: whatever it made is removed.
            while !stop.load(Ordering::Relaxed) {
                let _ = fs::rename(dir.join("sub"), dir.join("held"));
                let _ = std::os::unix::fs::symlink("../outside", dir.join("sub"));
                let _ = fs::remove_file(dir.join("sub"));
                let _ = fs::remove_dir_all(dir.join("sub"));
                let _ = fs::rename(dir.join("held"), dir.join("sub"));
            }
        }
    });
    let store = file::new(&dir, None);
    let options = CallOptions::default();
    for _ in 0..2000 {
        let set = store.set("sub/x", b"in", options).await;
        let delete = store.delete("sub/x", options).await;
        for e in [set.err(), delete.err()].into_iter().flatten() {
            assert_eq!(e.kind(), Some(Kind::NotFound), "{e}");
        }
    }
    stop.store(true, Ordering::Relaxed);
    flipper.join().unwrap();
    let outside: Vec<_> = fs::read_dir(root.join("outside"))
        .unwrap()
        .map(|e| e.unwrap().file_name())
        .collect();
    assert_eq!(outside, ["x"], "files made or removed outside dir");
    let x = fs::read(root.join("outside/x")).unwrap();
    assert_eq!(x, b"out", "a write reached outside dir");
}
