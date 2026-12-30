import { For, Show, createEffect, createSignal, on, onCleanup, onMount } from 'solid-js';
import { invoke } from '@tauri-apps/api/core';
import { Check, ChevronDown, Gift, LayoutDashboard, RefreshCw, Server, TriangleAlert, UserRound, Users } from 'lucide-solid';
import { gm, type Account, type Batch, type Catalog, type GmOperation, type GmStatus, type Status, type Summary } from '../api';
import { loadGameMeta, type GameMeta } from '../game';
import ServerPanel from './ServerPanel';
import AccountPanel from './AccountPanel';
import GiftPanel from './GiftPanel';
import Dashboard from './Dashboard';

const tabs = [
  { id: 'overview', name: 'Resumen', icon: LayoutDashboard, subtitle: 'Estado de Mint, cuentas y accesos rápidos.' },
  { id: 'server', name: 'Servidor', icon: Server, subtitle: 'Instala, actualiza y enciende Mint en este PC.' },
  { id: 'accounts', name: 'Cuentas', icon: Users, subtitle: 'Personajes, inventario, armas y misiones de la cuenta elegida.' },
  { id: 'gifts', name: 'Dar y mejorar', icon: Gift, subtitle: 'Catálogo visual para añadir objetos, armas, personajes y progreso.' },
] as const;

type TabId = (typeof tabs)[number]['id'];

export default function App() {
  const [tab, setTab] = createSignal<TabId>('overview');
  const [status, setStatus] = createSignal<Status>();
  const [gmStatus, setGmStatus] = createSignal<GmStatus>();
  const [accounts, setAccounts] = createSignal<Summary[]>([]);
  const [uid, setUid] = createSignal('');
  const [account, setAccount] = createSignal<Account>();
  const [catalog, setCatalog] = createSignal<Catalog>();
  const [meta, setMeta] = createSignal<GameMeta>();
  const [toast, setToast] = createSignal<{ text: string; error: boolean }>();
  const [refreshing, setRefreshing] = createSignal(false);
  const [managerBusy, setManagerBusy] = createSignal<'start' | 'play' | ''>('');
  let toastTimer: number | undefined;

  function notify(text: string, error = false) {
    if (!text) return;
    setToast({ text, error });
    window.clearTimeout(toastTimer);
    toastTimer = window.setTimeout(() => setToast(undefined), error ? 9000 : 4500);
  }

  async function refreshStatus() {
    try { setStatus(await invoke<Status>('manager_status')); } catch (e) { notify(String(e), true); }
  }

  async function loadGmStatus() {
    if (!status()?.running) { setGmStatus(undefined); return; }
    try { setGmStatus(await gm<GmStatus>('GET', 'status')); } catch { setGmStatus(undefined); }
  }

  async function loadAccounts() {
    if (!status()?.running) {
      setAccounts([]);
      setAccount(undefined);
      return;
    }
    try {
      if (!catalog()) setCatalog(await gm<Catalog>('GET', 'catalog'));
      const list = await gm<Summary[]>('GET', 'accounts');
      setAccounts(list);
      const next = list.find((a) => a.uid === uid()) ?? list.find((a) => a.online) ?? list[0];
      if (!next) {
        setUid('');
        setAccount(undefined);
        return;
      }
      if (next.uid !== uid()) setUid(next.uid);
      setAccount(await gm<Account>('GET', `accounts/${next.uid}`));
    } catch (e) { notify(String(e), true); }
  }

  async function refreshAll() {
    if (refreshing()) return;
    setRefreshing(true);
    try {
      await refreshStatus();
      if (status()?.running) {
        await loadGmStatus();
        await loadAccounts();
      } else {
        setAccounts([]);
        setAccount(undefined);
        setCatalog(undefined);
        setGmStatus(undefined);
      }
    } finally { setRefreshing(false); }
  }

  /** Sends one order for the chosen account. The server says what it did and whether the game got it live. */
  async function order(operation: string, body: object = {}) {
    try {
      const done = await gm<{ message: string; live: boolean }>('POST', `accounts/${uid()}/${operation}`, body);
      notify(`Hecho: ${done.message}${done.live ? ' (enviado al juego)' : ' (se verá al entrar)'}`);
      return true;
    } catch (e) { notify(String(e), true); return false; }
    finally { await loadAccounts(); }
  }

  const batch: Batch = async (operations: GmOperation[]) => {
    if (!uid() || !operations.length) return false;
    let done = 0;
    try {
      for (const step of operations) {
        await gm<{ message: string; live: boolean }>('POST', `accounts/${uid()}/${step.operation}`, step.body ?? {});
        done++;
      }
      notify(`Hecho: ${done} ${done === 1 ? 'operación aplicada' : 'operaciones aplicadas'}`);
      return true;
    } catch (e) {
      notify(done ? `Se aplicaron ${done} de ${operations.length}. ${String(e)}` : String(e), true);
      return false;
    } finally { await loadAccounts(); }
  };

  async function quickManager(action: 'start' | 'play') {
    if (managerBusy()) return false;
    setManagerBusy(action);
    try {
      await invoke(action === 'start' ? 'manager_start' : 'manager_play');
      notify(action === 'start' ? 'Mint está encendido' : 'Abriendo el juego');
      await refreshStatus();
      if (status()?.running) {
        await loadGmStatus();
        await loadAccounts();
      }
      return true;
    } catch (e) { notify(String(e), true); return false; }
    finally { setManagerBusy(''); }
  }

  function openAccount(accountUid: string) {
    setUid(accountUid);
    setTab('accounts');
  }

  onMount(() => {
    void refreshAll();
    void loadGameMeta().then(setMeta);
    const statusTimer = window.setInterval(() => void refreshStatus(), 3000);
    const gmTimer = window.setInterval(() => void loadGmStatus(), 5000);
    onCleanup(() => {
      window.clearInterval(statusTimer);
      window.clearInterval(gmTimer);
    });
  });

  createEffect(on(() => status()?.running, (running) => {
    if (running) {
      void loadGmStatus();
      void loadAccounts();
    } else {
      setAccounts([]);
      setAccount(undefined);
      setCatalog(undefined);
      setGmStatus(undefined);
    }
  }));
  createEffect(on(uid, () => void loadAccounts(), { defer: true }));

  const online = () => accounts().find((a) => a.online);
  const currentTab = () => tabs.find((entry) => entry.id === tab()) ?? tabs[0];

  const picker = () => (
    <Show when={accounts().length > 0} fallback={<span class="account-none">Sin cuentas todavía</span>}>
      <label class="account-switch" title="Cuenta activa">
        <UserRound size={15} />
        <select class="account-select" aria-label="Cuenta" value={uid()} onChange={(e) => setUid(e.currentTarget.value)}>
          <For each={accounts()}>{(a) => (
            <option value={a.uid}>{a.name || 'Sin nombre'} · nivel {a.level} · {a.uid}{a.online ? ' · en partida' : ''}</option>
          )}</For>
        </select>
        <ChevronDown size={14} />
      </label>
    </Show>
  );

  return (
    <div class="app-shell">
      <aside class="sidebar">
        <div class="sidebar-top">
          <div class="brand">
            <div class="brand-avatar"><img src="/brand.webp" alt="" /></div>
            <div><div class="brand-name">MINT</div><div class="brand-sub">GM TOOLS</div></div>
          </div>
          <div class="sidebar-caption">CONTROL CENTER</div>
          <nav class="nav-list" aria-label="Secciones">
            <For each={tabs}>{(x) => (
              <button class={`nav-item ${tab() === x.id ? 'active-nav' : ''}`} aria-current={tab() === x.id ? 'page' : undefined} onClick={() => setTab(x.id)}>
                <span class="nav-icon"><x.icon size={17} /></span><span>{x.name}</span>
              </button>
            )}</For>
          </nav>
        </div>
        <div class="sidebar-bottom">
          <div class="side-status-card">
            <div class="status-line">
              <span class={`status-dot ${status()?.running ? 'online' : ''}`} />
              <span>{status()?.running ? 'Mint encendido' : 'Mint apagado'}</span>
              <span class="version-chip">{status()?.appVersion ?? '—'}</span>
            </div>
            <Show when={online()}>{(a) => (
              <div class="side-player"><span class="status-dot online" /><span>En partida: <b>{a().name || a().uid}</b></span></div>
            )}</Show>
            <div class="side-meta">
              <div><span>Cuentas</span><b>{accounts().length || '—'}</b></div>
              <div><span>Catálogo</span><b>{catalog() ? `${catalog()!.items.length} obj.` : '—'}</b></div>
            </div>
          </div>
          <button class="sidebar-link" onClick={() => setTab('server')}><Server size={14} /> Administrar servidor</button>
        </div>
      </aside>

      <div class="app-column">
        <header class="topbar">
          <div class="topbar-heading">
            <div class="topbar-kicker"><span class="kicker-dot" />MINT · {currentTab().name.toUpperCase()}</div>
            <h1 class="topbar-title">{currentTab().name}</h1>
            <p class="topbar-subtitle">{currentTab().subtitle}</p>
          </div>
          <div class="topbar-actions">
            <Show when={tab() !== 'server' && status()?.running}>{picker()}</Show>
            <button class="icon-button topbar-refresh" aria-label="Recargar" title="Recargar datos" onClick={() => void refreshAll()}>
              <RefreshCw size={16} class={refreshing() ? 'spin' : ''} />
            </button>
          </div>
        </header>

        <main class="main-scroll content-scroll">
          <Show when={tab() === 'overview'}>
            <Dashboard
              status={status()} gmStatus={gmStatus()} accounts={accounts()} account={account()} catalog={catalog()} meta={meta()}
              order={order} batch={batch} quickManager={quickManager} managerBusy={managerBusy()}
              onTab={setTab} onOpenAccount={openAccount}
            />
          </Show>
          <Show when={tab() === 'server'}>
            <ServerPanel status={status()} refresh={refreshAll} notify={notify} />
          </Show>
          <Show when={tab() !== 'server' && tab() !== 'overview'}>
            <Show when={status()?.running} fallback={
              <div class="surface-card empty-state"><Server size={30} /><h2>Mint está apagado</h2>
                <p>Las cuentas y el catálogo se abren cuando Mint está encendido.</p>
                <button class="primary-button" onClick={() => setTab('server')}>Ir a Servidor</button></div>
            }>
              <Show when={account()} fallback={<div class="surface-card empty-state"><Users size={30} /><h2>Sin cuentas todavía</h2>
                <p>Entra una vez al juego y la cuenta aparecerá aquí.</p></div>}>
                {(a) => (
                  <Show when={tab() === 'accounts'} fallback={
                    <Show when={catalog()}>{(c) => <GiftPanel account={a()} catalog={c()} meta={meta()} order={order} batch={batch} notify={notify} />}</Show>
                  }>
                    <AccountPanel account={a()} catalog={catalog()} meta={meta()} order={order} batch={batch} reload={loadAccounts} notify={notify} />
                  </Show>
                )}
              </Show>
            </Show>
          </Show>
        </main>
      </div>

      <Show when={toast()}>{(x) => (
        <div class={`toast ${x().error ? 'toast-error' : ''}`} role={x().error ? 'alert' : 'status'}>
          <span class="toast-icon">{x().error ? <TriangleAlert size={14} /> : <Check size={14} />}</span>{x().text}
        </div>
      )}</Show>
    </div>
  );
}
