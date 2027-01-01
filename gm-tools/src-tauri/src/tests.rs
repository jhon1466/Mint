//! `cargo test` checks the rules; with MINT_TEST_ZIP (a package of scripts/publish-server.ps1) it also installs, updates and runs
//! the real server in a temporary folder and on other ports, without touching the hosts file or the user's accounts.
use super::*;
use sha2::{Digest, Sha256};
use std::fs;
use std::io::{Read, Write};
use std::net::TcpListener;
use std::sync::{Arc, Mutex as Lock};

fn temp_home(name: &str) -> Home {
    let root = std::env::temp_dir().join(format!("mint-gm-test-{}-{name}", std::process::id()));
    let _ = fs::remove_dir_all(&root);
    let server = root.join("server-home");
    Home { accounts: server.join("data"), root: server }
}
fn quiet() -> Box<Progress> {
    Box::new(|_, _, _| {})
}

/// A stand-in for GitHub: serves the given paths, 404 for the rest.
fn fake_github(files: Arc<Lock<Vec<(String, Vec<u8>)>>>) -> u16 {
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    let port = listener.local_addr().unwrap().port();
    std::thread::spawn(move || {
        for stream in listener.incoming() {
            let (mut stream, files) = (stream.unwrap(), files.clone());
            std::thread::spawn(move || {
                let (mut request, mut buf) = (Vec::new(), [0u8; 4096]);
                while !request.windows(4).any(|w| w == b"\r\n\r\n") {
                    let n = stream.read(&mut buf).unwrap_or(0);
                    if n == 0 { return; }
                    request.extend_from_slice(&buf[..n]);
                }
                let path = String::from_utf8_lossy(&request).split(' ').nth(1).unwrap_or("").to_string();
                let body = files.lock().unwrap().iter().find(|(p, _)| *p == path).map(|(_, b)| b.clone());
                let status = if body.is_some() { "200 OK" } else { "404 Not Found" };
                let body = body.unwrap_or_default();
                let _ = write!(stream, "HTTP/1.1 {status}\r\nContent-Length: {}\r\nConnection: close\r\n\r\n", body.len());
                let _ = stream.write_all(&body);
            });
        }
    });
    port
}

#[test]
fn only_known_operations_reach_the_server() {
    assert!(allowed("GET", "accounts") && allowed("POST", "accounts/100/items") && allowed("DELETE", "accounts/a-1"));
    assert!(allowed("POST", "accounts/1/character-breakthrough") && allowed("POST", "accounts/1/character-awaken") &&
        allowed("POST", "accounts/1/fashions") && allowed("POST", "accounts/1/all-fashions") &&
        allowed("POST", "accounts/1/vehicles") && allowed("POST", "accounts/1/all-vehicles"));
    for (method, path) in [("POST", "accounts"), ("GET", "../status"), ("DELETE", "accounts/"), ("POST", "accounts/1/rename"),
        ("PUT", "accounts/1"), ("GET", "accounts/1?x=1"), ("GET", "accounts/%2e%2e"), ("POST", "accounts/1/items/2")] {
        assert!(!allowed(method, path), "{method} {path}");
    }
}

#[test]
fn moves_legacy_accounts_into_the_server_folder() {
    let base = std::env::temp_dir().join(format!("mint-legacy-test-{}", std::process::id()));
    let _ = fs::remove_dir_all(&base);
    let legacy = base.join("Mint");
    let root = base.join("MintServer");
    let accounts = root.join("data");
    let backups = root.join("backups");
    fs::create_dir_all(&legacy).unwrap();
    fs::create_dir_all(&accounts).unwrap();
    fs::write(legacy.join("players-story.db"), "database").unwrap();
    fs::write(legacy.join("players-story.json"), "legacy-json").unwrap();
    fs::write(legacy.join("unrelated.txt"), "leave me").unwrap();
    fs::write(accounts.join("mint-ca.pfx"), "certificate").unwrap();

    let backup = crate::install::migrate_legacy_accounts_from(&legacy, &accounts, &backups).unwrap().unwrap();
    assert_eq!(fs::read_to_string(accounts.join("players-story.db")).unwrap(), "database");
    assert_eq!(fs::read_to_string(accounts.join("players-story.json")).unwrap(), "legacy-json");
    assert_eq!(fs::read_to_string(backup.join("players-story.db")).unwrap(), "database");
    assert_eq!(fs::read_to_string(accounts.join("mint-ca.pfx")).unwrap(), "certificate");
    assert!(!legacy.join("players-story.db").exists() && !legacy.join("players-story.json").exists());
    assert!(legacy.join("unrelated.txt").exists());

    assert!(crate::install::migrate_legacy_accounts_from(&legacy, &accounts, &backups).unwrap().is_none());
    fs::write(legacy.join("players-story.db"), "older").unwrap();
    assert!(crate::install::migrate_legacy_accounts_from(&legacy, &accounts, &backups).unwrap().is_none());
    assert_eq!(fs::read_to_string(accounts.join("players-story.db")).unwrap(), "database");
    let _ = fs::remove_dir_all(&base);
}

#[test]
fn versions_compare_by_number() {
    assert!(install::version_key("0.1.10") > install::version_key("v0.1.9"));
    assert!(install::version_key("0.2.0") > install::version_key("0.1.99"));
}

#[test]
fn a_bad_package_changes_nothing() {
    let home = temp_home("bad");
    fs::create_dir_all(home.current()).unwrap();
    fs::write(home.current().join("mark"), "old").unwrap();
    let zip = home.path("x.zip");
    fs::write(&zip, "not a zip").unwrap();
    assert!(install::install_zip(&home, &zip, "1.0.0", &*quiet()).is_err());
    let mut z = zip::ZipWriter::new(fs::File::create(&zip).unwrap());
    z.start_file("readme.txt", zip::write::SimpleFileOptions::default()).unwrap();
    z.finish().unwrap();
    assert!(install::install_zip(&home, &zip, "1.0.0", &*quiet()).unwrap_err().contains("no es un paquete"));
    assert_eq!(fs::read_to_string(home.current().join("mark")).unwrap(), "old");
    assert!(!home.path("server").join("staging").exists());
    fs::remove_dir_all(home.root.parent().unwrap()).unwrap();
}

/// Replaces a program while it is running, as GM Tools does with itself.
#[tokio::test]
async fn gm_tools_replaces_itself_while_running() {
    let system = std::path::PathBuf::from(std::env::var_os("SystemRoot").unwrap()).join("System32");
    let (before, after) = (fs::read(system.join("ping.exe")).unwrap(), fs::read(system.join("whoami.exe")).unwrap());
    let home = temp_home("self");
    let folder = home.root.parent().unwrap().join("con espacios");
    fs::create_dir_all(&folder).unwrap();
    let exe = folder.join("Mint-GM-Tools (1).exe");
    fs::write(&exe, &before).unwrap();
    let mut running = Command::new(&exe).args(["-n", "60", "127.0.0.1"]).stdout(std::process::Stdio::null()).spawn().unwrap();

    let files = Arc::new(Lock::new(vec![]));
    let port = fake_github(files.clone());
    let api = format!("http://127.0.0.1:{port}/latest");
    let publish = |sha: &str| {
        let url = |n: &str| json!({ "name": n, "browser_download_url": format!("http://127.0.0.1:{port}/{n}") });
        *files.lock().unwrap() = vec![
            ("/latest".into(), json!({ "assets": [url("manifest.json"), url(install::APP_EXE)] }).to_string().into_bytes()),
            ("/manifest.json".into(), json!({ "version": "0.2.10", "gmTools": "0.2.10", "assets": { install::APP_EXE: { "sha256": sha } } }).to_string().into_bytes()),
            (format!("/{}", install::APP_EXE), after.clone()),
        ];
    };
    publish(&"0".repeat(64));
    let bad = install::latest(&api).await.unwrap().unwrap();
    assert!(install::update_app(&home, &bad, "0.2.9", &exe, true, &*quiet()).await.unwrap_err().contains("SHA-256"));
    assert_eq!(fs::read(&exe).unwrap(), before, "a bad download changes nothing");

    publish(&format!("{:x}", Sha256::digest(&after)));
    let release = install::latest(&api).await.unwrap().unwrap();
    for same in ["0.2.10", "0.3.0", "dev"] {
        assert!(!install::update_app(&home, &release, same, &exe, true, &*quiet()).await.unwrap(), "{same}");
    }
    assert!(install::update_app(&home, &release, "0.2.9", &exe, true, &*quiet()).await.unwrap());
    assert!(running.try_wait().unwrap().is_none(), "the old one keeps running until it closes");
    assert_eq!(fs::read(&exe).unwrap(), after);
    assert!(Command::new(&exe).output().unwrap().status.success(), "the new one opens");
    assert!(!install::update_app(&home, &release, "0.2.9", &exe, true, &*quiet()).await.unwrap(), "it must not restart forever");

    let cleaning = { let exe = exe.clone(); std::thread::spawn(move || install::clean_app_update(&exe)) };
    std::thread::sleep(Duration::from_millis(700));
    running.kill().unwrap();
    running.wait().unwrap();
    cleaning.join().unwrap();
    assert_eq!(fs::read_dir(&folder).unwrap().count(), 1, "nothing left next to the program");
    fs::remove_dir_all(home.root.parent().unwrap()).unwrap();
}

#[tokio::test]
async fn install_update_and_run_the_real_server() {
    let Ok(package) = std::env::var("MINT_TEST_ZIP") else { return eprintln!("MINT_TEST_ZIP not set: skipped") };
    let bytes = fs::read(&package).unwrap();
    let sha = format!("{:x}", Sha256::digest(&bytes));
    let files = Arc::new(Lock::new(vec![]));
    let port = fake_github(files.clone());
    let api = format!("http://127.0.0.1:{port}/latest");
    let publish = |version: &str, sha: &str| {
        let url = |n: &str| json!({ "name": n, "browser_download_url": format!("http://127.0.0.1:{port}/{n}") });
        let manifest = format!("\u{feff}{}", json!({ "version": version, "gmTools": "99.0.0", "assets": { install::SERVER_ZIP: { "sha256": sha } } }));
        *files.lock().unwrap() = vec![
            ("/latest".into(), json!({ "assets": [url("manifest.json"), url(install::SERVER_ZIP)] }).to_string().into_bytes()),
            ("/manifest.json".into(), manifest.into_bytes()),
            (format!("/{}", install::SERVER_ZIP), bytes.clone()),
        ];
    };
    let home = temp_home("full");
    let database = home.database("story");
    fs::create_dir_all(&home.accounts).unwrap();

    assert!(install::latest(&api).await.unwrap().is_none(), "nothing published yet");
    publish("0.0.1", &"0".repeat(64));
    let release = install::latest(&api).await.unwrap().unwrap();
    assert!(release.newer_app("dev").is_none(), "a local build must not replace itself");
    assert!(install::install_release(&home, &release, &*quiet()).await.unwrap_err().contains("SHA-256"));
    assert!(!home.installed());
    publish("0.0.1", &sha);
    let release = install::latest(&api).await.unwrap().unwrap();
    assert!(install::install_release(&home, &release, &*quiet()).await.unwrap());
    assert!(home.installed());
    assert!(!install::install_release(&home, &release, &*quiet()).await.unwrap(), "same version installed twice");

    let ports = server::Ports { sdk: 28080, gate: 28031, world: 28130, gm: 28040, https: None };
    let mut running = server::start(&home, ports, &database, true).await.unwrap();
    assert!(running.failed().is_none() && ports.busy().len() == 4);
    assert!(server::start(&home, ports, &database, true).await.err().unwrap().contains("en uso"), "second copy");
    let http = reqwest::Client::builder().no_proxy().build().unwrap();
    let url = format!("http://127.0.0.1:{}/api/gm/catalog", ports.gm);
    assert_eq!(http.get(&url).send().await.unwrap().status(), 401);
    let catalog: Value = http.get(&url).header("X-GM-Token", &running.token).send().await.unwrap().json().await.unwrap();
    assert!(catalog["items"].as_array().unwrap().len() > 1000);
    server::stop(&home, running);
    assert!(ports.busy().is_empty(), "ports free after stopping");

    // Updating again keeps the accounts and a copy of them.
    let mut s = home.settings();
    s.server_version = Some("0.0.0".into());
    home.save(&s).unwrap();
    assert!(install::install_release(&home, &release, &*quiet()).await.unwrap());
    let backup = fs::read_dir(home.path("backups")).unwrap().flatten().next().unwrap().path();
    assert_eq!(fs::read(backup.join("players-story.db")).unwrap(), fs::read(&database).unwrap());
    assert!(home.path("server").join("previous").exists());

    // If GM Tools dies, the server goes with it (dropping the job is what Windows does then).
    let mut running = server::start(&home, ports, &database, true).await.unwrap();
    let mut children = std::mem::take(&mut running.children);
    drop(running);
    for (_, c) in &mut children { c.wait().unwrap(); }
    assert!(ports.busy().is_empty());
    fs::remove_dir_all(home.root.parent().unwrap()).unwrap();
}

/// The program, the server and the screens must know the same operations: one missing here is refused before reaching Mint.
#[test]
fn every_operation_of_the_server_and_the_screens_is_allowed() {
    let tools = std::path::Path::new(env!("CARGO_MANIFEST_DIR")).parent().unwrap();
    let api = std::fs::read_to_string(tools.join("../src/Mint.GameServer/Gm/GmApi.cs")).unwrap();
    let quoted = |text: &str, mark: char| text.split(mark).next().filter(|x| !x.is_empty() && x.chars().all(|c| c.is_ascii_lowercase() || c == '-')).map(String::from);
    let mut server: Vec<String> = api.lines().map(str::trim).filter_map(|line| {
        let name = line.strip_prefix("case \"").or_else(|| line.strip_prefix('"')).and_then(|x| quoted(x, '"'))?;
        let rest = line.split_once(&format!("\"{name}\"")).unwrap().1.trim_start();
        (rest.starts_with("=>") || rest.starts_with(':')).then_some(name)
    }).collect();
    server.sort();
    server.dedup();
    let mut known: Vec<String> = OPERATIONS.iter().map(|x| x.to_string()).collect();
    known.sort();
    assert!(server.len() > 20, "the operations of the server were not found");
    assert_eq!(known, server);

    let mut used = 0;
    for file in std::fs::read_dir(tools.join("src/components")).unwrap() {
        let path = file.unwrap().path();
        let text = std::fs::read_to_string(&path).unwrap();
        for mark in ["order('", "operation: '", "? 'equip-", ": 'equip-", "? 'fork-", ": 'module-"] {
            for piece in text.split(mark).skip(1) {
                let start = if mark.starts_with(['?', ':']) { &mark[3..] } else { "" };
                let Some(name) = quoted(piece, '\'') else { continue };
                used += 1;
                assert!(allowed("POST", &format!("accounts/1/{start}{name}")), "{}: {start}{name}", path.display());
            }
        }
    }
    assert!(used > 20, "the operations of the screens were not found");
    assert!(allowed("GET", "accounts/1/needs?ids=1019%2C1075&level=80&ability=10&fork=80&module=20&extras=false"));
    for path in ["accounts/1/needs/x", "accounts/1/needs?ids=../x", "accounts/1/other?ids=1", "status?x=1", "accounts/?ids=1"] {
        assert!(!allowed("GET", path), "{path}");
    }
}

#[test]
fn a_refused_update_says_why() {
    let log = std::path::Path::new("logs/update-check.log");
    let failed = install::check_failure(true, "tablas\nFAIL installed copy, account file: disco lleno\n\n", log);
    assert!(failed.contains("no pasó su prueba") && failed.contains("disco lleno") && failed.contains("update-check.log"), "{failed}");
    let slow = install::check_failure(false, "", log);
    assert!(slow.contains("tardó demasiado") && slow.contains("no escribió nada"), "{slow}");
}
