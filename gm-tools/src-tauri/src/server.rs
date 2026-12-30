//! Starts and stops Mint, in the same order and with the same options as scripts/start-mint.ps1.
use crate::install::{e, hidden, tail, Home};
use crate::job::Job;
use std::fs;
use std::net::{TcpListener, UdpSocket};
use std::path::Path;
use std::process::{Child, Command, Stdio};
use std::time::Duration;

#[derive(Clone, Copy)]
pub struct Ports {
    pub sdk: u16,
    pub gate: u16,
    pub world: u16,
    pub gm: u16,
    /// HTTPS for the game's server list. None = tests: no hosts change.
    pub https: Option<u16>,
}
pub const PORTS: Ports = Ports { sdk: 18080, gate: 30031, world: 30130, gm: 30040, https: Some(443) };

impl Ports {
    pub fn busy(&self) -> Vec<u16> {
        // A wildcard bind may succeed over a loopback listener, so both are tried.
        let tcp = |p: &u16| ["127.0.0.1", "0.0.0.0"].iter().any(|ip| TcpListener::bind((*ip, *p)).is_err());
        let mut busy: Vec<u16> = [self.sdk, self.gate, self.gm].into_iter().chain(self.https).filter(tcp).collect();
        if ["127.0.0.1", "0.0.0.0"].iter().any(|ip| UdpSocket::bind((*ip, self.world)).is_err()) {
            busy.push(self.world);
        }
        busy
    }
}

pub struct Running {
    pub children: Vec<(&'static str, Child)>,
    pub token: String,
    pub ports: Ports,
    job: Job,
}

impl Running {
    /// The program that closed by itself, if any.
    pub fn failed(&mut self) -> Option<&'static str> {
        self.children.iter_mut().find_map(|(name, c)| (!matches!(c.try_wait(), Ok(None))).then_some(*name))
    }
}

fn program(home: &Home, name: &str) -> Command {
    let mut c = Command::new(home.current().join(name));
    c.current_dir(home.current());
    c
}

/// Removes the temporary hosts lines, also those of a session that ended badly.
pub fn clean_hosts(home: &Home) {
    let _ = hidden(program(home, "Mint.Launcher.exe").arg("--cleanup")).stdin(Stdio::null()).stdout(Stdio::null()).stderr(Stdio::null()).status();
}

pub fn stop(home: &Home, mut running: Running) {
    for (_, child) in running.children.iter_mut().rev() {
        let _ = child.kill();
        let _ = child.wait();
    }
    let uses_hosts = running.ports.https.is_some();
    drop(running);
    if uses_hosts {
        clean_hosts(home);
    }
}

pub async fn start(home: &Home, ports: Ports, database: &Path, new_account: bool) -> Result<Running, String> {
    if !home.installed() {
        return Err("El servidor todavía no está instalado.".into());
    }
    let busy = ports.busy();
    if !busy.is_empty() {
        let list: Vec<String> = busy.iter().map(|p| p.to_string()).collect();
        return Err(format!("Los puertos {} ya están en uso. Si abriste Mint con start-mint.ps1, ciérralo primero.", list.join(", ")));
    }
    let (logs, data) = (home.path("logs"), home.path("data"));
    for folder in [&logs, &data, &home.accounts] {
        fs::create_dir_all(folder).map_err(e)?;
    }
    if ports.https.is_some() {
        clean_hosts(home);
    }
    let mut secret = [0u8; 24];
    getrandom::getrandom(&mut secret).map_err(e)?;
    let token: String = secret.iter().map(|b| format!("{b:02x}")).collect();
    let mut running = Running { children: vec![], token, ports, job: Job::new()? };

    let result = start_programs(home, &mut running, database, new_account, &logs, &data).await;
    match result {
        Ok(()) => Ok(running),
        Err(err) => {
            stop(home, running);
            Err(err)
        }
    }
}

async fn start_programs(home: &Home, running: &mut Running, database: &Path, new_account: bool, logs: &Path, data: &Path) -> Result<(), String> {
    let ports = running.ports;
    let mut sdk = program(home, "Mint.SdkServer.exe");
    sdk.env("ASPNETCORE_URLS", format!("http://127.0.0.1:{}", ports.sdk));
    launch(running, logs, "sdk", sdk)?;

    let mut game = program(home, "Mint.GameServer.exe");
    game.args(["serve", "--port", &ports.gate.to_string(), "--world", &format!("127.0.0.1:{}", ports.world)])
        .env("MINT_PLAYER_DB", database).env("MINT_DIAGNOSTICS", data)
        .env("MINT_GM_TOKEN", &running.token).env("MINT_GM_PORT", ports.gm.to_string());
    if new_account {
        game.arg("--new-account");
    }
    launch(running, logs, "game", game)?;

    let http = reqwest::Client::builder().no_proxy().timeout(Duration::from_secs(3)).build().map_err(e)?;
    let list = format!("http://127.0.0.1:{}/clientRes/OB-NTE-ServerList/serverlist_hhOS.json", ports.sdk);
    let status = format!("http://127.0.0.1:{}/api/gm/status", ports.gm);
    let mut ready = false;
    for _ in 0..120 {
        tokio::time::sleep(Duration::from_millis(500)).await;
        check(running, logs)?;
        let ok = |r: Result<reqwest::Response, reqwest::Error>| r.is_ok_and(|x| x.status().is_success());
        if ok(http.get(&list).send().await) && ok(http.get(&status).header("X-GM-Token", &running.token).send().await) {
            ready = true;
            break;
        }
    }
    if !ready {
        return Err("El servidor no respondió en un minuto. Mira el registro.".into());
    }
    if ports.https.is_some() {
        let mut proxy = program(home, "Mint.Launcher.exe");
        // GM Tools opens the game itself, once everything is ready.
        proxy.args(["--no-launch", "--sdk", &format!("http://127.0.0.1:{}", ports.sdk), "--ca"]).arg(data.join("mint-ca.pfx"));
        launch(running, logs, "proxy", proxy)?;
        for _ in 0..60 {
            tokio::time::sleep(Duration::from_millis(500)).await;
            check(running, logs)?;
            if tail(&logs.join("proxy.log"), 50).contains("hosts: CDN") {
                return Ok(());
            }
        }
        return Err("La conexión del juego con Mint no se preparó a tiempo. Mira el registro.".into());
    }
    Ok(())
}

fn launch(running: &mut Running, logs: &Path, name: &'static str, mut command: Command) -> Result<(), String> {
    let file = logs.join(format!("{name}.log"));
    if file.exists() {
        let _ = fs::rename(&file, logs.join(format!("{name}.anterior.log")));
    }
    let log = fs::File::create(&file).map_err(e)?;
    let mut child = hidden(command.stdin(Stdio::null()).stdout(log.try_clone().map_err(e)?).stderr(log)).spawn()
        .map_err(|x| format!("No se pudo abrir {name}: {x}"))?;
    if let Err(err) = running.job.add(&child) {
        let _ = child.kill();
        return Err(err);
    }
    running.children.push((name, child));
    Ok(())
}

fn check(running: &mut Running, logs: &Path) -> Result<(), String> {
    match running.failed() {
        None => Ok(()),
        Some(name) => {
            let log = tail(&logs.join(format!("{name}.log")), 200);
            let reason = log.lines().find(|l| l.contains("Exception:") || l.contains("ERROR")).or_else(|| log.lines().last()).unwrap_or("sin detalles");
            Err(format!("Mint se cerró al arrancar ({name}): {}", reason.trim()))
        }
    }
}
