import { Show, createEffect, createMemo, createSignal, on, onCleanup, onMount } from 'solid-js';
import { invoke } from '@tauri-apps/api/core';
import { listen } from '@tauri-apps/api/event';
import { FolderOpen, Gamepad2, HardDrive, LoaderCircle, Play, RefreshCw, Server, Square, Terminal } from 'lucide-solid';
import type { Notify, Settings, Status } from '../api';
import { t } from '../i18n';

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
    return run('save', () => invoke('manager_settings', { autoUpdate, account, gameDir }), t('toast.saved'));
  };
  const readLog = async () => { try { setLog(await invoke<string>('manager_log', { name: logName() })); } catch { setLog(''); } };

  onMount(() => {
    const timer = window.setInterval(() => void readLog(), 3000);
    const events = listen<Progress>('manager-progress', (ev) => { setProgress(ev.payload); if (finished()) void props.refresh(); });
    onCleanup(() => { window.clearInterval(timer); void events.then((off) => off()); });
  });
  createEffect(on(logName, () => void readLog()));
  const savedDir = createMemo(() => s()?.settings.gameDir); // a new status with the same folder keeps what is being typed
  createEffect(on(savedDir, (gameDir) => { if (gameDir !== undefined) setDir(undefined); }, { defer: true }));

  return (
    <div class="page server-page">
      <section class="surface-card server-hero">
        <div class="server-hero-top">
          <div class="server-identity">
            <div class={`server-mark ${s()?.running ? 'is-online' : ''}`}><Server size={26} /></div>
            <div>
              <div class="eyebrow">{t('srv.eyebrow')}</div>
              <h2 class="server-title">{s()?.running ? t('srv.ready') : s()?.installed ? t('srv.waiting') : t('srv.prepare')}</h2>
              <p class="server-sub">
                {s()?.running ? t('srv.readyDesc') : s()?.installed ? t('srv.waitingDesc') : t('srv.prepareDesc')}
              </p>
            </div>
          </div>
          <div class="server-versions">
            <div><span>{t('dash.server')}</span><b>{s()?.installed ? s()?.settings.serverVersion ?? '—' : t('status.uninstalled')}</b></div>
            <div><span>GM Tools</span><b>{s()?.appVersion ?? '—'}</b></div>
          </div>
        </div>
        <div class="server-controls">
          <Show when={s()?.running} fallback={
            <button class="primary-button" disabled={busy() || !s()?.installed} onClick={() => void run('start', () => invoke('manager_start'), t('toast.mintStarted'))}>
              <Show when={working() === 'start'} fallback={<Play size={15} />}><LoaderCircle size={15} class="spin" /></Show>{working() === 'start' ? t('dash.starting') : t('dash.startMint')}
            </button>
          }>
            <button class="primary-button" disabled={busy() || !s()?.gameFound} onClick={() => void run('play', () => invoke('manager_play'), t('toast.openingGame'))}><Gamepad2 size={15} /> {t('dash.openGame')}</button>
            <button class="danger-button" disabled={busy()} onClick={() => void run('stop', () => invoke('manager_stop'), t('toast.mintStopped'))}><Square size={14} /> {t('srv.stopMint')}</button>
          </Show>
          <button class="secondary-button" disabled={busy() || s()?.running} onClick={() => void run('update', () => invoke('manager_update'))}><RefreshCw size={14} /> {t('srv.checkUpdates')}</button>
        </div>
        <Show when={progress()}>{(p) => (
          <div class="server-progress" aria-live="polite">
            <div class="progress-caption"><span class={p().stage === 'error' ? 'text-rose' : ''}>{p().message}</span><b>{Math.round(p().pct)}%</b></div>
            <Show when={!finished()}><div class="progress-track"><div class="progress-fill" style={{ width: `${p().pct}%` }} /></div></Show>
          </div>
        )}</Show>
        <Show when={s() && !s()!.installed && !working()}>
          <div class="notice notice-info"><HardDrive size={15} /><span>{t('srv.notInstalledNotice')}</span></div>
        </Show>
        <Show when={s()?.available && s()?.running}>
          <div class="notice notice-warn"><RefreshCw size={15} /><span>{t('srv.newVersionNotice', { v: s()!.available! })}</span></div>
        </Show>
        <Show when={s()?.busyPorts.length}>
          <div class="notice notice-warn"><Server size={15} /><span>{t('srv.busyPortsNotice', { ports: s()!.busyPorts.join(', ') })}</span></div>
        </Show>
        <Show when={s()?.startupError}>
          <div class="notice notice-warn"><HardDrive size={15} /><span>{t('srv.startupErrorNotice', { err: s()!.startupError! })}</span></div>
        </Show>
      </section>

      <div class="server-grid">
        <section class="surface-card settings-card">
          <div class="panel-heading"><div><div class="eyebrow">{t('srv.config')}</div><h3 class="panel-title">{t('srv.saveAndFolder')}</h3></div><div class="panel-icon"><HardDrive size={17} /></div></div>
          <label class="field-label">{t('srv.save')}
            <select class="input-field" disabled={s()?.running || busy()} value={s()?.settings.account} onChange={(e) => void save({ account: e.currentTarget.value as Settings['account'] })}>
              <option value="story">{t('srv.save.story')}</option>
              <option value="new">{t('srv.save.new')}</option>
              <option value="old">{t('srv.save.old')}</option>
            </select>
          </label>
          <p class="card-caption">{t('srv.saveNote1')}</p>
          <p class="card-caption">{t('srv.saveNote2')} <code>{s()?.dataDir}\data</code>.</p>
          <label class="field-label folder-label">{t('srv.gameFolder')}
            <span class="folder-line"><input class="input-field flex-1" value={dir() ?? s()?.settings.gameDir ?? ''} onInput={(e) => setDir(e.currentTarget.value)} />
              <button class="secondary-button" disabled={busy() || dir() === undefined} onClick={() => void save({ gameDir: dir()! })}>{t('srv.saveBtn')}</button></span>
          </label>
          <Show when={s() && !s()!.gameFound}><p class="field-error">{t('srv.gameNotFound')}</p></Show>
          <label class="check-line"><input type="checkbox" checked={s()?.settings.autoUpdate} onChange={(e) => void save({ autoUpdate: e.currentTarget.checked })} /><span>{t('srv.autoUpdate')}</span></label>
        </section>

        <section class="surface-card logs-card">
          <div class="panel-heading">
            <div><div class="eyebrow">{t('srv.diag')}</div><h3 class="panel-title">{t('srv.log')}</h3></div>
            <div class="heading-actions">
              <button class="quiet-button" onClick={() => void run('folder', () => invoke('manager_open_folder'))}><FolderOpen size={14} /> {t('srv.openFolder')}</button>
            </div>
          </div>
          <div class="log-tabs" role="tablist" aria-label={t('srv.log')}>
            <button class={`log-tab ${logName() === 'game' ? 'is-active' : ''}`} onClick={() => setLogName('game')}><Terminal size={14} /> {t('srv.log.game')}</button>
            <button class={`log-tab ${logName() === 'proxy' ? 'is-active' : ''}`} onClick={() => setLogName('proxy')}>{t('srv.log.proxy')}</button>
            <button class={`log-tab ${logName() === 'sdk' ? 'is-active' : ''}`} onClick={() => setLogName('sdk')}>{t('srv.log.sdk')}</button>
          </div>
          <pre class="log-console">{log() || t('srv.noLog')}</pre>
        </section>
      </div>
    </div>
  );
}
