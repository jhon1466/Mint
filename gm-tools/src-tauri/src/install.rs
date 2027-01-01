//! Installs and updates the server. Everything lives in %LOCALAPPDATA%\MintServer:
//!
//!   server\current\   published server (from the GitHub release zip)
//!   server\previous\  the version before the last update
//!   backups\          copy of the accounts before every update
//!   data\             accounts (players*.db), logs, diagnostics and the local certificate
//!   state.json        installed version + settings
//!
//! Accounts were in %LOCALAPPDATA%\Mint in older versions. `migrate_legacy_accounts` moves them into `data\`
//! (with a backup) on the first start, so the whole server lives under %LOCALAPPDATA%\MintServer.
//! Updates come from the latest GitHub release, described by its manifest.json (written by
//! .github/workflows/release.yml). A download that does not match its SHA-256 is never installed.

use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::collections::HashMap;
use std::fs;
use std::io::{Read, Write};
use std::os::windows::process::CommandExt;
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::time::Duration;

pub const RELEASES: &str = "https://api.github.com/repos/jhon1466/Mint/releases/latest";
pub const SERVER_ZIP: &str = "mint-server-win-x64.zip";
pub const APP_EXE: &str = "Mint-GM-Tools.exe";
pub const PROGRAMS: [&str; 3] = ["Mint.SdkServer.exe", "Mint.GameServer.exe", "Mint.Launcher.exe"];
pub const APP_VERSION: &str = match option_env!("MINT_BUILD_VERSION") {
    Some(v) => v,
    None => "dev",
};
const KEPT_BACKUPS: usize = 10;

pub type Progress = dyn Fn(&str, f64, String) + Send + Sync;

pub fn e<E: std::fmt::Display>(err: E) -> String {
    err.to_string()
}

pub fn hidden(cmd: &mut Command) -> &mut Command {
    cmd.creation_flags(0x0800_0000) // CREATE_NO_WINDOW
}

#[derive(Serialize, Deserialize, Clone)]
#[serde(rename_all = "camelCase", default)]
pub struct Settings {
    pub server_version: Option<String>,
    pub game_dir: String,
    pub auto_update: bool,
    /// story (default), new (no prologue) or old (everything unlocked).
    pub account: String,
    /// Last update of GM Tools ("version|exe"): if that exe is still older, it is not replaced again on its own.
    pub app_update: Option<String>,
}
impl Default for Settings {
    fn default() -> Self {
        Settings {
            server_version: None,
            game_dir: r"C:\Program Files\Neverness To Everness".into(),
            auto_update: true,
            account: "story".into(),
            app_update: None,
        }
    }
}

#[derive(Clone)]
pub struct Home {
    pub root: PathBuf,
    pub accounts: PathBuf,
}
impl Home {
    pub fn standard() -> Self {
        let local = std::env::var_os("LOCALAPPDATA").map(PathBuf::from).unwrap_or_else(std::env::temp_dir);
        let root = local.join("MintServer");
        let accounts = root.join("data");
        Home { accounts, root }
    }
    pub fn path(&self, rel: &str) -> PathBuf {
        self.root.join(rel)
    }
    pub fn current(&self) -> PathBuf {
        self.path("server").join("current")
    }
    pub fn installed(&self) -> bool {
        PROGRAMS.iter().all(|x| self.current().join(x).exists())
    }
    pub fn database(&self, account: &str) -> PathBuf {
        self.accounts.join(match account {
            "old" => "players.db",
            "new" => "players-new.db",
            _ => "players-story.db",
        })
    }
    pub fn settings(&self) -> Settings {
        fs::read_to_string(self.path("state.json")).ok().and_then(|s| serde_json::from_str(&s).ok()).unwrap_or_default()
    }
    pub fn save(&self, s: &Settings) -> Result<(), String> {
        fs::create_dir_all(&self.root).map_err(e)?;
        let tmp = self.path("state.json.tmp");
        fs::write(&tmp, serde_json::to_vec_pretty(s).map_err(e)?).map_err(e)?;
        fs::rename(tmp, self.path("state.json")).map_err(e)
    }

    /// Moves the old %LOCALAPPDATA%\Mint account files into the server folder, keeping a copy in backups.
    pub fn migrate_legacy_accounts(&self) -> Result<Option<PathBuf>, String> {
        let local = std::env::var_os("LOCALAPPDATA").map(PathBuf::from).unwrap_or_else(std::env::temp_dir);
        migrate_legacy_accounts_from(&local.join("Mint"), &self.accounts, &self.path("backups"))
    }

    /// Copies the accounts before an update; keeps the last ones.
    fn backup_accounts(&self) -> Result<(), String> {
        let files: Vec<PathBuf> = ["story", "new", "old"].iter().map(|a| self.database(a)).filter(|f| f.exists()).collect();
        if files.is_empty() {
            return Ok(());
        }
        let stamp = std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map_err(e)?.as_millis();
        let folder = self.path("backups").join(format!("{stamp}"));
        fs::create_dir_all(&folder).map_err(e)?;
        for f in files {
            fs::copy(&f, folder.join(f.file_name().unwrap())).map_err(|x| format!("No se pudo copiar la cuenta antes de actualizar: {x}"))?;
        }
        let mut all: Vec<PathBuf> = fs::read_dir(self.path("backups")).map_err(e)?.flatten().map(|x| x.path()).filter(|x| x.is_dir()).collect();
        all.sort();
        for old in all.iter().take(all.len().saturating_sub(KEPT_BACKUPS)) {
            let _ = fs::remove_dir_all(old);
        }
        Ok(())
    }
}

fn is_account_file(name: &std::ffi::OsStr) -> bool {
    name.to_str().is_some_and(|value| value.to_ascii_lowercase().starts_with("players"))
}

/// Copies every `players*` file to a backup, then to the new accounts folder, verifies sizes and finally removes
/// the old copies. An already-populated accounts folder is never touched.
pub(crate) fn migrate_legacy_accounts_from(legacy: &Path, accounts: &Path, backups: &Path) -> Result<Option<PathBuf>, String> {
    if !legacy.is_dir() {
        return Ok(None);
    }
    let mut sources: Vec<PathBuf> = fs::read_dir(legacy)
        .map_err(e)?
        .flatten()
        .filter(|entry| entry.file_type().map(|kind| kind.is_file()).unwrap_or(false))
        .map(|entry| entry.path())
        .filter(|path| path.file_name().is_some_and(is_account_file))
        .collect();
    sources.sort();
    if sources.is_empty() {
        return Ok(None);
    }
    let occupied = fs::read_dir(accounts)
        .ok()
        .into_iter()
        .flatten()
        .flatten()
        .any(|entry| is_account_file(&entry.file_name()));
    if occupied {
        return Ok(None);
    }
    fs::create_dir_all(accounts).map_err(e)?;
    let stamp = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map_err(e)?
        .as_millis();
    let backup = backups.join(format!("legacy-accounts-{stamp}"));
    fs::create_dir_all(&backup).map_err(e)?;
    for source in &sources {
        let destination = backup.join(source.file_name().unwrap());
        fs::copy(source, &destination).map_err(|error| format!("No se pudo respaldar {}: {error}", source.display()))?;
    }

    let mut copied = Vec::new();
    for source in &sources {
        let destination = accounts.join(source.file_name().unwrap());
        if destination.exists() {
            for path in &copied {
                let _ = fs::remove_file(path);
            }
            return Err(format!("Ya existe {} en la carpeta nueva.", destination.display()));
        }
        if let Err(error) = fs::copy(source, &destination) {
            for path in &copied {
                let _ = fs::remove_file(path);
            }
            return Err(format!("No se pudo mover {}: {error}", source.display()));
        }
        copied.push(destination);
    }
    for (source, destination) in sources.iter().zip(copied.iter()) {
        if fs::metadata(source).map(|meta| meta.len()).ok() != fs::metadata(destination).map(|meta| meta.len()).ok() {
            for path in &copied {
                let _ = fs::remove_file(path);
            }
            return Err(format!("La copia de {} está incompleta.", source.display()));
        }
    }
    for source in &sources {
        let _ = fs::remove_file(source);
    }
    if fs::read_dir(legacy).map(|mut entries| entries.next().is_none()).unwrap_or(false) {
        let _ = fs::remove_dir(legacy);
    }
    Ok(Some(backup))
}

#[derive(Deserialize, Clone)]
struct Asset {
    sha256: String,
}
#[derive(Deserialize, Clone)]
struct Manifest {
    version: String,
    #[serde(rename = "gmTools")]
    gm_tools: Option<String>,
    assets: HashMap<String, Asset>,
}
#[derive(Clone)]
pub struct Release {
    manifest: Manifest,
    urls: HashMap<String, String>,
}
impl Release {
    pub fn version(&self) -> &str {
        &self.manifest.version
    }
    /// A newer GM Tools; local builds ("dev") never replace themselves.
    pub fn newer_app(&self, current: &str) -> Option<&str> {
        self.manifest.gm_tools.as_deref().filter(|v| current != "dev" && version_key(v) > version_key(current))
    }
    fn asset(&self, name: &str) -> Result<(&str, &str), String> {
        match (self.urls.get(name), self.manifest.assets.get(name)) {
            (Some(url), Some(a)) if a.sha256.len() == 64 => Ok((url, &a.sha256)),
            _ => Err(format!("La versión publicada no trae {name}.")),
        }
    }
}

pub fn version_key(v: &str) -> Vec<u64> {
    v.split(|c: char| !c.is_ascii_digit()).filter(|x| !x.is_empty()).map(|x| x.parse().unwrap_or(0)).collect()
}

fn http() -> Result<reqwest::Client, String> {
    reqwest::Client::builder().user_agent(format!("Mint-GM-Tools/{APP_VERSION}")).connect_timeout(Duration::from_secs(15)).build().map_err(e)
}

/// None = nothing published yet.
pub async fn latest(api: &str) -> Result<Option<Release>, String> {
    let client = http()?;
    let failed = |x: reqwest::Error| format!("No se pudo consultar GitHub: {}", x.without_url());
    let timeout = Duration::from_secs(30);
    let answer = client.get(api).header("Accept", "application/vnd.github+json").timeout(timeout).send().await.map_err(failed)?;
    if answer.status() == reqwest::StatusCode::NOT_FOUND {
        return Ok(None);
    }
    let release: serde_json::Value = answer.error_for_status().map_err(failed)?.json().await.map_err(failed)?;
    let urls: HashMap<String, String> = release["assets"].as_array().into_iter().flatten()
        .filter_map(|a| Some((a["name"].as_str()?.to_string(), a["browser_download_url"].as_str()?.to_string()))).collect();
    let url = urls.get("manifest.json").ok_or("La última versión publicada no tiene manifest.json.")?;
    let text = client.get(url).timeout(timeout).send().await.map_err(failed)?.error_for_status().map_err(failed)?.text().await.map_err(failed)?;
    // PowerShell may write a byte order mark.
    let manifest = serde_json::from_str(text.trim_start_matches('\u{feff}')).map_err(|x| format!("manifest.json no es válido: {x}"))?;
    Ok(Some(Release { manifest, urls }))
}

async fn download(progress: &Progress, url: &str, dest: &Path, sha256: &str, label: &str) -> Result<(), String> {
    let failed = |x: reqwest::Error| format!("Falló la descarga de {label}: {}", x.without_url());
    let mut answer = http()?.get(url).send().await.map_err(failed)?.error_for_status().map_err(failed)?;
    let total = answer.content_length().unwrap_or(0) as f64;
    fs::create_dir_all(dest.parent().unwrap()).map_err(e)?;
    let part = dest.with_extension("part");
    let mut file = fs::File::create(&part).map_err(e)?;
    let (mut hasher, mut done, mut shown) = (Sha256::new(), 0f64, 0f64);
    while let Some(chunk) = tokio::time::timeout(Duration::from_secs(60), answer.chunk()).await
        .map_err(|_| format!("La descarga de {label} se quedó parada."))?.map_err(failed)? {
        file.write_all(&chunk).map_err(e)?;
        hasher.update(&chunk);
        done += chunk.len() as f64;
        if total > 0.0 && done / total - shown >= 0.01 {
            shown = done / total;
            progress("download", shown * 100.0, format!("Descargando {label}…"));
        }
    }
    drop(file);
    if !format!("{:x}", hasher.finalize()).eq_ignore_ascii_case(sha256) {
        let _ = fs::remove_file(&part);
        return Err(format!("{label}: la descarga no coincide con la publicada (SHA-256). No se cambió nada."));
    }
    fs::rename(&part, dest).map_err(e)
}

/// Installs the server of a release. False = that version was already installed.
pub async fn install_release(home: &Home, release: &Release, progress: &Progress) -> Result<bool, String> {
    if home.installed() && home.settings().server_version.as_deref() == Some(release.version()) {
        return Ok(false);
    }
    let (url, sha) = release.asset(SERVER_ZIP)?;
    let zip = home.path("downloads").join(SERVER_ZIP);
    download(progress, url, &zip, sha, "el servidor").await?;
    let result = install_zip(home, &zip, release.version(), progress);
    let _ = fs::remove_file(&zip);
    result.map(|_| true)
}

/// Unpacks a server package, tries it and only then puts it in place. The server must be stopped.
/// `version` is the one of the release: it is what is compared later, whatever the package says.
pub fn install_zip(home: &Home, zip: &Path, version: &str, progress: &Progress) -> Result<(), String> {
    let staging = home.path("server").join("staging");
    let _ = fs::remove_dir_all(&staging);
    progress("install", 10.0, "Descomprimiendo el servidor…".into());
    let unpacked = fs::File::open(zip).map_err(e).and_then(|f| zip::ZipArchive::new(f).map_err(e)).and_then(|mut z| z.extract(&staging).map_err(e));
    let checked = unpacked.map_err(|x| format!("El paquete no se pudo abrir: {x}")).and_then(|_| {
        if !PROGRAMS.iter().all(|x| staging.join(x).exists()) {
            return Err("Ese archivo no es un paquete del servidor de Mint.".into());
        }
        progress("install", 60.0, "Probando la versión nueva…".into());
        test_server(home, &staging)
    });
    if let Err(err) = checked {
        let _ = fs::remove_dir_all(&staging);
        return Err(format!("{err} No se cambió nada."));
    }

    progress("install", 85.0, "Guardando una copia de las cuentas…".into());
    home.backup_accounts()?;
    let (current, previous) = (home.current(), home.path("server").join("previous"));
    let _ = fs::remove_dir_all(&previous);
    if current.exists() {
        fs::rename(&current, &previous).map_err(|x| format!("No se pudo apartar la versión anterior: {x}"))?;
    }
    if let Err(err) = fs::rename(&staging, &current) {
        let _ = fs::rename(&previous, &current);
        return Err(format!("No se pudo instalar ({err}); sigue la versión anterior."));
    }
    let mut settings = home.settings();
    settings.server_version = Some(version.to_string());
    home.save(&settings)
}

/// Longest wait for the check: on a slow disk, loading the tables for the first time takes a while.
const CHECK_LIMIT: Duration = Duration::from_secs(600);

/// What to tell when the new version is not accepted. The whole output stays in `log`.
pub fn check_failure(finished: bool, output: &str, log: &Path) -> String {
    let reason = if finished { "La versión nueva no pasó su prueba." } else { "La versión nueva tardó demasiado en probarse en este PC." };
    let last = output.lines().map(str::trim).filter(|l| !l.is_empty()).next_back().unwrap_or("la prueba no escribió nada");
    format!("{reason} Detalle: {last}. Registro: {}.", log.display())
}

/// Runs the server's own offline check with a throwaway account.
fn test_server(home: &Home, folder: &Path) -> Result<(), String> {
    let scratch = home.path("server").join("check");
    let _ = fs::remove_dir_all(&scratch);
    fs::create_dir_all(&scratch).map_err(e)?;
    let logs = home.path("logs");
    fs::create_dir_all(&logs).map_err(e)?;
    let log_path = logs.join("update-check.log"); // kept: without it nobody can tell why an update was refused
    let log = fs::File::create(&log_path).map_err(e)?;
    let mut child = hidden(Command::new(folder.join("Mint.GameServer.exe")).arg("gm-check").current_dir(&scratch)
        .env("MINT_PLAYER_DB", scratch.join("players.db")).env("MINT_DIAGNOSTICS", &scratch).env_remove("MINT_GM_TOKEN")
        .stdin(Stdio::null()).stdout(log.try_clone().map_err(e)?).stderr(log)).spawn().map_err(|x| format!("El servidor nuevo no se puede abrir: {x}."))?;
    let mut passed = None;
    let started = std::time::Instant::now();
    while started.elapsed() < CHECK_LIMIT {
        if let Some(status) = child.try_wait().map_err(e)? {
            passed = Some(status.success());
            break;
        }
        std::thread::sleep(Duration::from_millis(500));
    }
    if passed.is_none() {
        let _ = child.kill();
        let _ = child.wait();
    }
    let _ = fs::remove_dir_all(&scratch);
    if passed == Some(true) { return Ok(()); }
    let output = fs::read(&log_path).map(|b| String::from_utf8_lossy(&b).into_owned()).unwrap_or_default();
    Err(check_failure(passed.is_some(), &output, &log_path))
}

/// Replaces `exe` (the running one) if the release has a newer GM Tools. True = the caller restarts it.
/// `automatic` never repeats an update that left the same old version, so it cannot restart forever.
pub async fn update_app(home: &Home, release: &Release, current: &str, exe: &Path, automatic: bool, progress: &Progress) -> Result<bool, String> {
    let Some(version) = release.newer_app(current) else { return Ok(false) };
    let mark = format!("{version}|{}", exe.display());
    let mut settings = home.settings();
    if automatic && settings.app_update.as_deref() == Some(mark.as_str()) {
        return Ok(false);
    }
    replace_app(home, release, exe, progress).await?;
    settings.app_update = Some(mark);
    home.save(&settings)?;
    Ok(true)
}

/// Deletes what an update leaves next to the exe; the old one may need a moment to close.
pub fn clean_app_update(exe: &Path) {
    let _ = fs::remove_file(exe.with_extension("new"));
    let old = exe.with_extension("old");
    for _ in 0..40 {
        if !old.exists() || fs::remove_file(&old).is_ok() {
            return;
        }
        std::thread::sleep(Duration::from_millis(500));
    }
}

async fn replace_app(home: &Home, release: &Release, exe: &Path, progress: &Progress) -> Result<(), String> {
    let (url, sha) = release.asset(APP_EXE)?;
    let fresh = home.path("downloads").join(APP_EXE);
    download(progress, url, &fresh, sha, "GM Tools").await?;
    let (new, old) = (exe.with_extension("new"), exe.with_extension("old"));
    let written = |x: std::io::Error| format!("No se pudo cambiar GM Tools en {}: {x}", exe.display());
    fs::copy(&fresh, &new).map_err(written)?; // may be another drive
    let _ = fs::remove_file(&fresh);
    let _ = fs::remove_file(&old);
    fs::rename(exe, &old).map_err(written)?; // Windows allows it while running
    if let Err(err) = fs::rename(&new, exe) {
        let _ = fs::rename(&old, exe);
        return Err(written(err));
    }
    Ok(())
}

/// The end of a log, tolerating text in the system code page.
pub fn tail(file: &Path, lines: usize) -> String {
    use std::io::{Seek, SeekFrom};
    let mut buf = Vec::new();
    if let Ok(mut f) = fs::File::open(file) {
        let len = f.metadata().map(|m| m.len()).unwrap_or(0);
        let _ = f.seek(SeekFrom::Start(len.saturating_sub(256 * 1024)));
        let _ = f.read_to_end(&mut buf);
    }
    let text = String::from_utf8_lossy(&buf);
    let all: Vec<&str> = text.lines().collect();
    all[all.len().saturating_sub(lines)..].join("\n")
}
