//! What the conformance cases cannot check through the `file` provider.

#![cfg(target_os = "linux")]

use std::path::Path;
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};
use std::{fs, thread};

use kleidouchos::{GetOptions, Kind, file};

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
