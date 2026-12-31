#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

mod install;
mod job;
mod server;

use install::{e, Home, Progress, Settings, APP_VERSION, RELEASES};
use serde::Serialize;
use serde_json::{json, Value};
use server::{Running, PORTS};
use std::path::{Path, PathBuf};
use std::process::Command;
use std::time::Duration;
use tauri::{AppHandle, Emitter, Manager, State};
use tokio::sync::Mutex;

const GAME_EXE: &str = "NTEGlobalLauncher.exe";
const REPO_URL: &str = "https://github.com/jhon1466/Mint";

struct App {
    home: Home,
    running: Mutex<Option<Running>>,
    /// Held while installing, starting or stopping: only one of them at a time.
    work: Mutex<()>,
    available: std::sync::Mutex<Option<String>>,
    http: reqwest::Client,
    /// Set when the old accounts could not be moved into the server folder.
    startup_error: Option<String>,
}

fn reporter(app: &AppHandle) -> Box<Progress> {
    let app = app.clone();
    Box::new(move |stage, pct, message| {
        let _ = app.emit("manager-progress", json!({ "stage": stage, "pct": pct, "message": message }));
    })
}

/// Keeps `running` true to what Windows says: if one program closed, the rest are closed too.
async fn refresh(app: &App) -> bool {
    let mut guard = app.running.lock().await;
    if guard.as_mut().is_some_and(|r| r.failed().is_some()) {
        let dead = guard.take().unwrap();
        let home = app.home.clone();
        let _ = tokio::task::spawn_blocking(move || server::stop(&home, dead)).await;
    }
    guard.is_some()
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct Status {
    app_version: &'static str,
    settings: Settings,
    installed: bool,
    running: bool,
    busy_ports: Vec<u16>,
    game_found: bool,
    available: Option<String>,
    data_dir: String,
    startup_error: Option<String>,
}

#[tauri::command]
async fn manager_status(app: State<'_, App>) -> Result<Status, String> {
    let working = app.work.try_lock().is_err();
    let running = if working { app.running.lock().await.is_some() } else { refresh(&app).await };
    let settings = app.home.settings();
    Ok(Status {
        app_version: APP_VERSION,
        installed: app.home.installed(),
        running,
        busy_ports: if running || working { vec![] } else { PORTS.busy() },
        game_found: Path::new(&settings.game_dir).join(GAME_EXE).exists(),
        available: app.available.lock().unwrap().clone(),
        data_dir: app.home.root.display().to_string(),
        startup_error: app.startup_error.clone(),
        settings,
    })
}

#[tauri::command]
async fn manager_start(app: State<'_, App>) -> Result<(), String> {
    let _work = app.work.try_lock().map_err(|_| "Espera a que termine lo que está en marcha.")?;
    if let Some(error) = &app.startup_error {
        return Err(format!("No se pudo mover la base de datos antigua a la carpeta del servidor: {error}. Cierra el juego y Mint y vuelve a abrir GM Tools."));
    }
    if refresh(&app).await {
        return Ok(());
    }
    let account = app.home.settings().account;
    let running = server::start(&app.home, PORTS, &app.home.database(&account), account != "old").await?;
    *app.running.lock().await = Some(running);
    Ok(())
}

async fn stop(app: &App) {
    if let Some(running) = app.running.lock().await.take() {
        let home = app.home.clone();
        let _ = tokio::task::spawn_blocking(move || server::stop(&home, running)).await;
    }
}

#[tauri::command]
async fn manager_stop(handle: AppHandle, app: State<'_, App>) -> Result<(), String> {
    let _work = app.work.try_lock().map_err(|_| "Espera a que termine lo que está en marcha.")?;
    stop(&app).await;
    // An update that was waiting for Mint to stop.
    if app.available.lock().unwrap().is_some() {
        tauri::async_runtime::spawn(async move { automatic_update(&handle).await });
    }
    Ok(())
}

#[tauri::command]
async fn manager_play(app: State<'_, App>) -> Result<(), String> {
    // Without Mint running the game would go to the official servers.
    if !refresh(&app).await {
        return Err("Primero inicia Mint.".into());
    }
    let dir = PathBuf::from(app.home.settings().game_dir);
    Command::new(dir.join(GAME_EXE)).current_dir(&dir).spawn().map(|_| ()).map_err(|x| format!("No se pudo abrir el juego: {x}"))
}

#[tauri::command]
async fn manager_settings(app: State<'_, App>, auto_update: bool, account: String, game_dir: String) -> Result<(), String> {
    let mut s = app.home.settings();
    if !["story", "new", "old"].contains(&account.as_str()) {
        return Err("Esa cuenta no existe.".into());
    }
    if account != s.account && refresh(&app).await {
        return Err("Detén Mint antes de cambiar de cuenta.".into());
    }
    let game_dir = game_dir.trim().trim_matches('"').to_string();
    if game_dir != s.game_dir && !Path::new(&game_dir).join(GAME_EXE).exists() {
        return Err(format!("En esa carpeta no está {GAME_EXE}."));
    }
    s.auto_update = auto_update;
    s.account = account;
    s.game_dir = game_dir;
    app.home.save(&s)
}

/// `automatic`: never interrupts a session; it only says that there is an update.
async fn update(handle: &AppHandle, automatic: bool) -> Result<String, String> {
    let app = handle.state::<App>();
    let release = match install::latest(RELEASES).await {
        // Without internet the automatic check is silent.
        Err(_) if automatic => return Ok(String::new()),
        answer => answer?,
    };
    let Some(release) = release else {
        return Ok("Todavía no hay ninguna versión publicada en GitHub.".into());
    };
    let pending = !app.home.installed() || app.home.settings().server_version.as_deref() != Some(release.version()) || release.newer_app(APP_VERSION).is_some();
    *app.available.lock().unwrap() = pending.then(|| release.version().to_string());
    if !pending {
        return Ok(format!("Ya tienes la última versión ({}).", release.version()));
    }
    let Ok(_work) = app.work.try_lock() else { return Err("Espera a que termine lo que está en marcha.".into()) };
    if refresh(&app).await {
        return if automatic { Ok(String::new()) } else { Err("Detén Mint antes de actualizar.".into()) };
    }
    let progress = reporter(handle);
    // GM Tools goes first: the new one installs the server when it opens, and a server that fails never holds it back.
    let exe = std::env::current_exe().map_err(e)?;
    let replaced = install::update_app(&app.home, &release, APP_VERSION, &exe, automatic, &*progress).await;
    if let Ok(true) = replaced {
        progress("done", 100.0, "GM Tools actualizado; reiniciando…".into());
        Command::new(exe).spawn().map_err(|x| format!("GM Tools ya está actualizado, pero no se pudo reabrir ({x}). Ciérralo y ábrelo."))?;
        handle.exit(0);
        return Ok(String::new());
    }
    install::install_release(&app.home, &release, &*progress).await?;
    replaced?;
    *app.available.lock().unwrap() = None;
    Ok(format!("Instalada la versión {}.", release.version()))
}

async fn automatic_update(handle: &AppHandle) {
    if handle.state::<App>().home.settings().auto_update {
        let result = update(handle, true).await;
        report(handle, &result);
    }
}

fn report(handle: &AppHandle, result: &Result<String, String>) {
    match result {
        Ok(text) if text.is_empty() => {}
        Ok(text) => reporter(handle)("done", 100.0, text.clone()),
        Err(text) => reporter(handle)("error", 0.0, text.clone()),
    }
}

#[tauri::command]
async fn manager_update(handle: AppHandle) -> Result<String, String> {
    let result = update(&handle, false).await;
    report(&handle, &result);
    result
}

#[tauri::command]
fn manager_log(app: State<'_, App>, name: String) -> Result<String, String> {
    if !["game", "proxy", "sdk"].contains(&name.as_str()) {
        return Err("Ese registro no existe.".into());
    }
    Ok(install::tail(&app.home.path("logs").join(format!("{name}.log")), 300))
}

#[tauri::command]
fn manager_open_folder(app: State<'_, App>) -> Result<(), String> {
    std::fs::create_dir_all(&app.home.root).map_err(e)?;
    Command::new("explorer").arg(&app.home.root).spawn().map(|_| ()).map_err(e)
}

#[tauri::command]
fn manager_open_github() -> Result<(), String> {
    Command::new("explorer").arg(REPO_URL).spawn().map(|_| ()).map_err(e)
}

/// The same list as `GmApi.cs`; a test compares both.
const OPERATIONS: [&str; 28] =
    ["items", "remove-item", "forks", "characters", "all-characters", "character-level", "character-breakthrough", "character-awaken",
     "fashions", "all-fashions", "vehicles", "all-vehicles", "role-level", "teleports", "finish-quest",
     "character-ability", "build", "equip-fork", "equip-module", "remove-module", "clear-modules", "fork-level", "module-level",
     "modules", "bond", "gift", "team", "team-active"];

fn allowed(method: &str, path: &str) -> bool {
    let (path, query) = path.split_once('?').map_or((path, None), |(p, q)| (p, Some(q)));
    let parts: Vec<&str> = path.split('/').collect();
    let uid = |u: &str| !u.is_empty() && u.chars().all(|c| c.is_ascii_alphanumeric() || c == '_' || c == '-');
    if let Some(query) = query {
        // Only the sum of materials takes parameters.
        return method == "GET" && matches!(parts.as_slice(), ["accounts", u, "needs"] if uid(u))
            && query.chars().all(|c| c.is_ascii_alphanumeric() || "_-,%&=".contains(c));
    }
    match (method, parts.as_slice()) {
        ("GET", ["status" | "catalog" | "accounts"]) => true,
        ("GET" | "DELETE", ["accounts", u]) => uid(u),
        ("POST", ["accounts", u, operation]) => uid(u) && OPERATIONS.contains(operation),
        _ => false,
    }
}

#[tauri::command]
async fn gm_request(app: State<'_, App>, method: String, path: String, body: Option<Value>) -> Result<Value, String> {
    if !allowed(&method, &path) {
        return Err("Esa operación no está permitida.".into());
    }
    let (token, port) = match app.running.lock().await.as_ref() {
        Some(r) => (r.token.clone(), r.ports.gm),
        None => return Err("Mint está apagado. Inícialo en la pestaña Servidor.".into()),
    };
    let mut request = app.http.request(method.parse().map_err(e)?, format!("http://127.0.0.1:{port}/api/gm/{path}")).header("X-GM-Token", token);
    if method == "POST" {
        request = request.json(&body.unwrap_or(json!({})));
    }
    let answer = request.send().await.map_err(|x| format!("Mint no contestó: {}", x.without_url()))?;
    let ok = answer.status().is_success();
    let value: Value = answer.json().await.map_err(|_| "Mint contestó algo que no se entiende.")?;
    if ok { Ok(value) } else { Err(value["error"].as_str().unwrap_or("Mint rechazó la operación.").to_string()) }
}

fn main() {
    let home = Home::standard();
    let startup_error = home.migrate_legacy_accounts().err();
    let app = App {
        home,
        running: Mutex::new(None),
        work: Mutex::new(()),
        available: std::sync::Mutex::new(None),
        http: reqwest::Client::builder().no_proxy().timeout(Duration::from_secs(30)).build().expect("http client"),
        startup_error,
    };
    tauri::Builder::default()
        .manage(app)
        .setup(|setup| {
            if let Ok(exe) = std::env::current_exe() {
                std::thread::spawn(move || install::clean_app_update(&exe));
            }
            let handle = setup.handle().clone();
            tauri::async_runtime::spawn(async move {
                let app = handle.state::<App>();
                // A session that ended badly may have left the hosts lines; not if another Mint is using them.
                if app.home.installed() && PORTS.busy().is_empty() {
                    let home = app.home.clone();
                    let _ = tokio::task::spawn_blocking(move || server::clean_hosts(&home)).await;
                }
                loop {
                    automatic_update(&handle).await;
                    tokio::time::sleep(Duration::from_secs(30 * 60)).await;
                }
            });
            Ok(())
        })
        .invoke_handler(tauri::generate_handler![
            manager_status, manager_start, manager_stop, manager_play, manager_settings, manager_update,
            manager_log, manager_open_folder, manager_open_github, gm_request
        ])
        .build(tauri::generate_context!())
        .expect("error starting Mint GM Tools")
        .run(|handle, event| {
            if let tauri::RunEvent::Exit = event {
                let app = handle.state::<App>();
                tauri::async_runtime::block_on(stop(&app));
            }
        });
}

#[cfg(test)]
mod tests;
