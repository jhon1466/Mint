import { Show, createEffect, createSignal, on, onCleanup, onMount } from 'solid-js';
import { invoke } from '@tauri-apps/api/core';
import { listen } from '@tauri-apps/api/event';
import { FolderOpen, Gamepad2, HardDrive, LoaderCircle, Play, RefreshCw, Server, Square, Terminal } from 'lucide-solid';
import type { Notify, Settings, Status } from '../api';

type Progress = { stage: string; pct: number; message: string };

export default function ServerPanel(props: { status?: Status; refresh: () => Promise<void>; notify: Notify }) {
  const [progress, setProgress] = createSignal<Progress>();
  const [working, setWorking] = createSignal('');
  const [log, setLog] = createSignal('');
  const [logName, setLogName] = createSignal('game');
  const [dir, setDir] = createSignal<string>();
  const s = () => props.status;
  const finished = () => ['done', 'error'].includes(progress()?.stage ?? 'done');
  const busy = () => !!working();

  async function run(what: string, action: () => Promise<unknown>, ok = '') {
    setWorking(what);
    setProgress(undefined);
    try { const text = await action(); props.notify(typeof text === 'string' ? text : ok); }
    catch (e) { props.notify(String(e), true); }
    finally { setWorking(''); await props.refresh(); }
  }
  const save = (change: Partial<Settings>) => {
    const { autoUpdate, account, gameDir } = { ...s()!.settings, ...change };
    return run('save', () => invoke('manager_settings', { autoUpdate, account, gameDir }), 'Guardado');
  };
  const readLog = async () => { try { setLog(await invoke<string>('manager_log', { name: logName() })); } catch { setLog(''); } };

  onMount(() => {
    const timer = window.setInterval(() => void readLog(), 3000);
    const events = listen<Progress>('manager-progress', (ev) => { setProgress(ev.payload); if (finished()) void props.refresh(); });
    onCleanup(() => { window.clearInterval(timer); void events.then((off) => off()); });
  });
  createEffect(on(logName, () => void readLog()));
  createEffect(on(() => s()?.settings.gameDir, (gameDir) => { if (gameDir !== undefined) setDir(undefined); }, { defer: true }));

  return (
    <div class="page server-page">
      <section class="surface-card server-hero">
        <div class="server-hero-top">
          <div class="server-identity">
            <div class={`server-mark ${s()?.running ? 'is-online' : ''}`}><Server size={26} /></div>
            <div>
              <div class="eyebrow">MINT SERVER · ESTE PC</div>
              <h2 class="server-title">{s()?.running ? 'Todo listo para jugar.' : s()?.installed ? 'Mint está esperando.' : 'Prepara Mint en un minuto.'}</h2>
              <p class="server-sub">
                {s()?.running ? 'El servidor local está encendido y escuchando en este equipo.' : s()?.installed ? 'Enciende el servidor para abrir el juego y administrar tus cuentas.' : 'Instala el servidor con «Buscar actualizaciones».'}
              </p>
            </div>
          </div>
          <div class="server-versions">
            <div><span>Servidor</span><b>{s()?.installed ? s()?.settings.serverVersion ?? '—' : 'Sin instalar'}</b></div>
            <div><span>GM Tools</span><b>{s()?.appVersion ?? '—'}</b></div>
          </div>
        </div>
        <div class="server-controls">
          <Show when={s()?.running} fallback={
            <button class="primary-button" disabled={busy() || !s()?.installed} onClick={() => void run('start', () => invoke('manager_start'), 'Mint está encendido')}>
              <Show when={working() === 'start'} fallback={<Play size={15} />}><LoaderCircle size={15} class="spin" /></Show>{working() === 'start' ? 'Iniciando…' : 'Iniciar Mint'}
            </button>
          }>
            <button class="primary-button" disabled={busy() || !s()?.gameFound} onClick={() => void run('play', () => invoke('manager_play'), 'Abriendo el juego')}><Gamepad2 size={15} /> Abrir el juego</button>
            <button class="danger-button" disabled={busy()} onClick={() => void run('stop', () => invoke('manager_stop'), 'Mint está apagado')}><Square size={14} /> Detener Mint</button>
          </Show>
          <button class="secondary-button" disabled={busy() || s()?.running} onClick={() => void run('update', () => invoke('manager_update'))}><RefreshCw size={14} /> Buscar actualizaciones</button>
        </div>
        <Show when={progress()}>{(p) => (
          <div class="server-progress" aria-live="polite">
            <div class="progress-caption"><span class={p().stage === 'error' ? 'text-rose' : ''}>{p().message}</span><b>{Math.round(p().pct)}%</b></div>
            <Show when={!finished()}><div class="progress-track"><div class="progress-fill" style={{ width: `${p().pct}%` }} /></div></Show>
          </div>
        )}</Show>
        <Show when={s() && !s()!.installed && !working()}>
          <div class="notice notice-info"><HardDrive size={15} /><span>El servidor no está instalado. Usa «Buscar actualizaciones».</span></div>
        </Show>
        <Show when={s()?.available && s()?.running}>
          <div class="notice notice-warn"><RefreshCw size={15} /><span>Hay una versión nueva ({s()!.available}). Se instalará cuando detengas Mint.</span></div>
        </Show>
        <Show when={s()?.busyPorts.length}>
          <div class="notice notice-warn"><Server size={15} /><span>Puertos en uso: {s()!.busyPorts.join(', ')}. Si abriste Mint con start-mint.ps1, ciérralo antes de iniciar aquí.</span></div>
        </Show>
        <Show when={s()?.startupError}>
          <div class="notice notice-warn"><HardDrive size={15} /><span>No se pudo mover la base de datos antigua a la carpeta del servidor: {s()?.startupError}</span></div>
        </Show>
      </section>

      <div class="server-grid">
        <section class="surface-card settings-card">
          <div class="panel-heading"><div><div class="eyebrow">CONFIGURACIÓN</div><h3 class="panel-title">Partida y carpeta</h3></div><div class="panel-icon"><HardDrive size={17} /></div></div>
          <label class="field-label">Partida
            <select class="input-field" disabled={s()?.running || busy()} value={s()?.settings.account} onChange={(e) => void save({ account: e.currentTarget.value as Settings['account'] })}>
              <option value="story">Historia: empieza en el prólogo</option>
              <option value="new">Cuenta nueva sin prólogo</option>
              <option value="old">La de siempre: todo desbloqueado</option>
            </select>
          </label>
          <p class="card-caption">Son las mismas partidas que usa start-mint.ps1. Se cambia con Mint apagado.</p>
          <p class="card-caption">Las partidas se guardan dentro de MintServer: <code>{s()?.dataDir}\data</code>.</p>
          <label class="field-label folder-label">Carpeta del juego
            <span class="folder-line"><input class="input-field flex-1" value={dir() ?? s()?.settings.gameDir ?? ''} onInput={(e) => setDir(e.currentTarget.value)} />
              <button class="secondary-button" disabled={busy() || dir() === undefined} onClick={() => void save({ gameDir: dir()! })}>Guardar</button></span>
          </label>
          <Show when={s() && !s()!.gameFound}><p class="field-error">Ahí no está NTEGlobalLauncher.exe.</p></Show>
          <label class="check-line"><input type="checkbox" checked={s()?.settings.autoUpdate} onChange={(e) => void save({ autoUpdate: e.currentTarget.checked })} /><span>Instalar automáticamente las versiones nuevas de GitHub</span></label>
        </section>

        <section class="surface-card logs-card">
          <div class="panel-heading">
            <div><div class="eyebrow">DIAGNÓSTICO</div><h3 class="panel-title">Registro</h3></div>
            <div class="heading-actions">
              <button class="quiet-button" onClick={() => void run('folder', () => invoke('manager_open_folder'))}><FolderOpen size={14} /> Abrir carpeta</button>
            </div>
          </div>
          <div class="log-tabs" role="tablist" aria-label="Registro">
            <button class={`log-tab ${logName() === 'game' ? 'is-active' : ''}`} onClick={() => setLogName('game')}><Terminal size={14} /> Juego</button>
            <button class={`log-tab ${logName() === 'proxy' ? 'is-active' : ''}`} onClick={() => setLogName('proxy')}>Conexión</button>
            <button class={`log-tab ${logName() === 'sdk' ? 'is-active' : ''}`} onClick={() => setLogName('sdk')}>Servidores</button>
          </div>
          <pre class="log-console">{log() || 'Aún no hay registro.'}</pre>
        </section>
      </div>
    </div>
  );
}
