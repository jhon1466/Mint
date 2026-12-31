import { For, Show, createEffect, createMemo, createSignal, on, onCleanup, onMount, Match, Switch } from 'solid-js';
import { invoke } from '@tauri-apps/api/core';
import { Check, ChevronDown, Gift, Globe, LayoutDashboard, RefreshCw, Server, TriangleAlert, UserRound, Users, Disc3, Heart, ListOrdered, Swords, Target, Wand2 } from 'lucide-solid';
import BondsPanel from './BondsPanel';
import BuildsPanel from './BuildsPanel';
import GearPanel from './GearPanel';
import PlannerPanel from './PlannerPanel';
import TeamsPanel from './TeamsPanel';
import TierPanel from './TierPanel';
import { gm, type Account, type Batch, type Catalog, type GmOperation, type GmStatus, type Status, type Summary } from '../api';
import { loadGameMeta, type GameMeta } from '../game';
import { LANGUAGES, lang, setLang, t, type Lang, type MessageKey } from '../i18n';
import ServerPanel from './ServerPanel';
import AccountPanel from './AccountPanel';
import GiftPanel from './GiftPanel';
import Dashboard from './Dashboard';

const tabs = [
  { id: 'overview', nameKey: 'tab.overview' as MessageKey, icon: LayoutDashboard, subKey: 'tab.overview.sub' as MessageKey },
  { id: 'server', nameKey: 'tab.server' as MessageKey, icon: Server, subKey: 'tab.server.sub' as MessageKey },
  { id: 'accounts', nameKey: 'tab.accounts' as MessageKey, icon: Users, subKey: 'tab.accounts.sub' as MessageKey },
  { id: 'builds', nameKey: 'tab.builds' as MessageKey, icon: Wand2, subKey: 'tab.builds.sub' as MessageKey },
  { id: 'gear', nameKey: 'tab.gear' as MessageKey, icon: Disc3, subKey: 'tab.gear.sub' as MessageKey },
  { id: 'plan', nameKey: 'tab.plan' as MessageKey, icon: Target, subKey: 'tab.plan.sub' as MessageKey },
  { id: 'teams', nameKey: 'tab.teams' as MessageKey, icon: Swords, subKey: 'tab.teams.sub' as MessageKey },
  { id: 'bonds', nameKey: 'tab.bonds' as MessageKey, icon: Heart, subKey: 'tab.bonds.sub' as MessageKey },
  { id: 'tiers', nameKey: 'tab.tiers' as MessageKey, icon: ListOrdered, subKey: 'tab.tiers.sub' as MessageKey },
  { id: 'gifts', nameKey: 'tab.gifts' as MessageKey, icon: Gift, subKey: 'tab.gifts.sub' as MessageKey },
] as const;

type TabId = (typeof tabs)[number]['id'];

function GitHubIcon(props: { size?: number }) {
  const size = () => props.size ?? 15;
  return (
    <svg width={size()} height={size()} viewBox="0 0 24 24" fill="currentColor" aria-hidden="true">
      <path d="M12 .5C5.65.5.5 5.65.5 12c0 5.08 3.29 9.39 7.86 10.91.57.1.78-.25.78-.55 0-.27-.01-1.17-.02-2.12-3.2.7-3.87-1.36-3.87-1.36-.52-1.33-1.28-1.68-1.28-1.68-1.05-.72.08-.7.08-.7 1.16.08 1.77 1.19 1.77 1.19 1.03 1.77 2.7 1.26 3.36.96.1-.75.4-1.26.73-1.55-2.55-.29-5.24-1.28-5.24-5.68 0-1.25.45-2.28 1.18-3.08-.12-.29-.51-1.46.11-3.04 0 0 .97-.31 3.17 1.18a10.98 10.98 0 0 1 5.78 0c2.2-1.49 3.17-1.18 3.17-1.18.62 1.58.23 2.75.11 3.04.74.8 1.18 1.83 1.18 3.08 0 4.41-2.69 5.39-5.26 5.67.41.36.78 1.06.78 2.14 0 1.54-.01 2.79-.01 3.17 0 .31.21.66.79.55A11.51 11.51 0 0 0 23.5 12C23.5 5.65 18.35.5 12 .5Z" />
    </svg>
  );
}

export default function App() {
  const [tab, setTab] = createSignal<TabId>('overview');
  // The app asks for these every few seconds: an answer with the same content must not touch the screen.
  const same = { equals: (a: unknown, b: unknown) => a === b || JSON.stringify(a) === JSON.stringify(b) };
  const [status, setStatus] = createSignal<Status | undefined>(undefined, same);
  const [gmStatus, setGmStatus] = createSignal<GmStatus | undefined>(undefined, same);
  const [accounts, setAccounts] = createSignal<Summary[]>([], same);
  const [uid, setUid] = createSignal('');
  const [account, setAccount] = createSignal<Account | undefined>(undefined, same);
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

  async function openGitHub() {
    try { await invoke('manager_open_github'); } catch (e) { notify(String(e), true); }
  }

  async function refreshStatus() {
    try { setStatus(await invoke<Status>('manager_status')); } catch (e) { notify(String(e), true); }
  }

  async function loadGmStatus() {
    if (!status()?.running) { setGmStatus(undefined); return; }
    try { setGmStatus(await gm<GmStatus>('GET', 'status')); } catch { setGmStatus(undefined); }
  }

  let loads = 0;
  /** @param quiet Periodic refresh: a failure is not shown, the next one comes in seconds. */
  async function loadAccounts(quiet = false) {
    const load = ++loads; // an older answer must not replace a newer one
    if (!status()?.running) {
      setAccounts([]);
      setAccount(undefined);
      return;
    }
    try {
      if (!catalog()) setCatalog(await gm<Catalog>('GET', 'catalog'));
      const list = await gm<Summary[]>('GET', 'accounts');
      if (load !== loads) return;
      setAccounts(list);
      const next = list.find((a) => a.uid === uid()) ?? list.find((a) => a.online) ?? list[0];
      if (!next) {
        setUid('');
        setAccount(undefined);
        return;
      }
      if (next.uid !== uid()) { setUid(next.uid); return; } // choosing an account loads it
      const loaded = await gm<Account>('GET', `accounts/${next.uid}`);
      if (load === loads) setAccount(loaded);
    } catch (e) { if (!quiet && load === loads) notify(String(e), true); }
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
      notify(t('toast.done', { where: done.live ? t('toast.live') : t('toast.nextLogin') }));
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
      notify(t('toast.batchDone', { count: done, unit: done === 1 ? t('toast.opOne') : t('toast.opMany') }));
      return true;
    } catch (e) {
      notify(done ? t('toast.batchPartial', { done, total: operations.length, error: String(e) }) : String(e), true);
      return false;
    } finally { await loadAccounts(); }
  };

  async function quickManager(action: 'start' | 'play') {
    if (managerBusy()) return false;
    setManagerBusy(action);
    try {
      await invoke(action === 'start' ? 'manager_start' : 'manager_play');
      notify(action === 'start' ? t('toast.mintStarted') : t('toast.openingGame'));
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
    document.documentElement.lang = lang();
    void refreshAll();
    void loadGameMeta().then(setMeta);
    const statusTimer = window.setInterval(() => void refreshStatus(), 3000);
    const gmTimer = window.setInterval(() => { void loadGmStatus(); if (status()?.running) void loadAccounts(true); }, 5000);
    onCleanup(() => {
      window.clearInterval(statusTimer);
      window.clearInterval(gmTimer);
    });
  });

  const running = createMemo(() => !!status()?.running); // only when it changes, not with every status
  createEffect(on(running, (running) => {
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
    <Show when={accounts().length > 0} fallback={<span class="account-none">{t('account.none')}</span>}>
      <label class="account-switch" title={t('account.active')}>
        <UserRound size={15} />
        <select class="account-select" aria-label={t('account.active')} value={uid()} onChange={(e) => setUid(e.currentTarget.value)}>
          <For each={accounts()}>{(a) => (
            <option value={a.uid} selected={a.uid === uid()}>
              {t('account.option', {
                name: a.name || t('account.unnamed'),
                level: a.level,
                uid: a.uid,
                online: a.online ? t('account.onlineSuffix') : '',
              })}
            </option>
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
          <div class="sidebar-caption">{t('nav.caption')}</div>
          <nav class="nav-list" aria-label={t('nav.sections')}>
            <For each={tabs}>{(x) => (
              <button class={`nav-item ${tab() === x.id ? 'active-nav' : ''}`} aria-current={tab() === x.id ? 'page' : undefined} onClick={() => setTab(x.id)}>
                <span class="nav-icon"><x.icon size={17} /></span><span>{t(x.nameKey)}</span>
              </button>
            )}</For>
          </nav>
        </div>
        <div class="sidebar-bottom">
          <div class="side-status-card">
            <div class="status-line">
              <span class={`status-dot ${status()?.running ? 'online' : ''}`} />
              <span>{status()?.running ? t('status.on') : t('status.off')}</span>
              <span class="version-chip">{status()?.appVersion ?? '—'}</span>
            </div>
            <Show when={online()}>{(a) => (
              <div class="side-player"><span class="status-dot online" /><span>{t('status.inGame')}: <b>{a().name || a().uid}</b></span></div>
            )}</Show>
            <div class="side-meta">
              <div><span>{t('status.accounts')}</span><b>{accounts().length || '—'}</b></div>
              <div><span>{t('status.catalog')}</span><b>{catalog() ? t('status.itemsShort', { n: catalog()!.items.length }) : '—'}</b></div>
            </div>
          </div>
          <button class="sidebar-link" onClick={() => setTab('server')}><Server size={14} /> {t('nav.manageServer')}</button>
          <button class="sidebar-link" title={t('nav.github.title')} onClick={() => void openGitHub()}><GitHubIcon size={14} /> {t('nav.github')}</button>
        </div>
      </aside>

      <div class="app-column">
        <header class="topbar">
          <div class="topbar-heading">
            <div class="topbar-kicker"><span class="kicker-dot" />MINT · {t(currentTab().nameKey).toUpperCase()}</div>
            <h1 class="topbar-title">{t(currentTab().nameKey)}</h1>
            <p class="topbar-subtitle">{t(currentTab().subKey)}</p>
          </div>
          <div class="topbar-actions">
            <Show when={tab() !== 'server' && status()?.running}>{picker()}</Show>
            <label class="account-switch" title={t('nav.language')}>
              <Globe size={15} />
              <select class="account-select" aria-label={t('nav.language')} value={lang()} onChange={(e) => setLang(e.currentTarget.value as Lang)}>
                <For each={LANGUAGES}>{(item) => <option value={item.id}>{item.label}</option>}</For>
              </select>
              <ChevronDown size={14} />
            </label>
            <button class="icon-button" aria-label={t('nav.github')} title={t('nav.github.title')} onClick={() => void openGitHub()}>
              <GitHubIcon size={16} />
            </button>
            <button class="icon-button topbar-refresh" aria-label={t('nav.reload')} title={t('nav.reload.title')} onClick={() => void refreshAll()}>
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
              <div class="surface-card empty-state"><Server size={30} /><h2>{t('empty.mintOff.title')}</h2>
                <p>{t('empty.mintOff.desc')}</p>
                <button class="primary-button" onClick={() => setTab('server')}>{t('empty.mintOff.btn')}</button></div>
            }>
              <Show when={account()} fallback={<div class="surface-card empty-state"><Users size={30} /><h2>{t('empty.noAccounts.title')}</h2>
                <p>{t('empty.noAccounts.desc')}</p></div>}>
                {(a) => (
                  <Show when={tab() === 'accounts'} fallback={
                    <Show when={catalog()}>{(c) => (
                      <Switch fallback={<GiftPanel account={a()} catalog={c()} meta={meta()} order={order} batch={batch} notify={notify} />}>
                        <Match when={tab() === 'builds'}><BuildsPanel account={a()} catalog={c()} meta={meta()} order={order} batch={batch} /></Match>
                        <Match when={tab() === 'gear'}><GearPanel account={a()} catalog={c()} meta={meta()} order={order} /></Match>
                        <Match when={tab() === 'plan'}><PlannerPanel account={a()} catalog={c()} meta={meta()} batch={batch} notify={notify} openBuilds={() => setTab('builds')} /></Match>
                        <Match when={tab() === 'teams'}><TeamsPanel account={a()} catalog={c()} meta={meta()} order={order} /></Match>
                        <Match when={tab() === 'bonds'}><BondsPanel account={a()} catalog={c()} meta={meta()} order={order} /></Match>
                        <Match when={tab() === 'tiers'}><TierPanel catalog={c()} meta={meta()} /></Match>
                      </Switch>
                    )}</Show>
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
