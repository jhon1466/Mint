import { For, Show, createSignal } from 'solid-js';
import { ArrowRight, ArrowUpRight, ChevronRight, Gamepad2, LoaderCircle, Package, Play, ScrollText, Server, Sparkles, Swords, TrendingUp, Users, Zap } from 'lucide-solid';
import type { Account, Batch, Catalog, GmOperation, GmStatus, Status, Summary } from '../api';
import { displayName, formatNumber, formatUptime, metaIcon, metaQuality, type GameMeta } from '../game';
import { t } from '../i18n';
import Media from './Media';

type Props = {
  status?: Status;
  gmStatus?: GmStatus;
  accounts: Summary[];
  account?: Account;
  catalog?: Catalog;
  meta?: GameMeta;
  order: (operation: string, body?: object) => Promise<boolean>;
  batch: Batch;
  quickManager: (action: 'start' | 'play') => Promise<boolean>;
  managerBusy: 'start' | 'play' | '';
  onTab: (tab: 'overview' | 'server' | 'accounts' | 'gifts') => void;
  onOpenAccount: (uid: string) => void;
};

export default function Dashboard(props: Props) {
  const [quickBusy, setQuickBusy] = createSignal('');
  const account = () => props.account;
  const maxLevel = () => props.catalog?.maxRoleLevel ?? 60;
  const online = () => props.accounts.find((a) => a.online);
  const missingCharacters = () => {
    if (!account() || !props.catalog) return 0;
    return props.catalog.characters.filter((c) => !c.protagonist && !account()!.characters.some((owned) => owned.id === c.id)).length;
  };
  const canAllCharacters = () => !!account() && !!props.catalog && missingCharacters() > 0;
  const canTeleports = () => !!account() && !!props.catalog && account()!.teleports < props.catalog!.teleports;
  const canMaxLevel = () => !!account() && !!props.catalog && account()!.summary.level < maxLevel();
  const canQuests = () => !!account() && account()!.quests.length > 0;

  async function quick(action: 'characters' | 'teleports' | 'level' | 'quests') {
    if (!account() || !props.catalog) return;
    setQuickBusy(action);
    try {
      if (action === 'characters') await props.order('all-characters');
      if (action === 'teleports') await props.order('teleports');
      if (action === 'level') await props.order('role-level', { level: maxLevel() });
      if (action === 'quests') {
        const operations: GmOperation[] = account()!.quests.map((quest) => ({ operation: 'finish-quest', body: { id: quest.id } }));
        await props.batch(operations);
      }
    } finally { setQuickBusy(''); }
  }

  const progress = () => Math.min(100, Math.max(0, ((account()?.summary.level ?? 0) / maxLevel()) * 100));
  const stats = () => [
    { label: t('dash.stat.accounts'), value: props.accounts.length, hint: online() ? t('dash.stat.accountsOnline') : t('dash.stat.accountsLocal'), icon: Users, tone: 'cyan' },
    { label: t('dash.stat.characters'), value: account()?.characters.length ?? 0, hint: props.catalog ? t('dash.stat.charactersHint', { n: props.catalog.characters.length }) : t('dash.stat.startToSee'), icon: Swords, tone: 'violet' },
    { label: t('dash.stat.items'), value: account()?.items.length ?? 0, hint: t('dash.stat.inBag'), icon: Package, tone: 'amber' },
    { label: t('dash.stat.forks'), value: account()?.forks.length ?? 0, hint: t('dash.stat.inArmory'), icon: Sparkles, tone: 'pink' },
  ];

  return (
    <div class="page dashboard-page">
      <section class="hero-card">
        <div class="hero-glow" />
        <div class="hero-copy">
          <div class="eyebrow"><span class="kicker-dot" />{t('dash.eyebrow')}</div>
          <h2>{t('dash.heroTitle1')}<br /><em>{t('dash.heroTitle2')}</em></h2>
          <p>{t('dash.heroDesc')}</p>
          <div class="hero-actions">
            <Show when={!props.status?.installed}>
              <button class="primary-button" onClick={() => props.onTab('server')}><Server size={15} /> {t('dash.installServer')}</button>
            </Show>
            <Show when={props.status?.installed && !props.status?.running}>
              <button class="primary-button" disabled={!!props.managerBusy} onClick={() => void props.quickManager('start')}>
                <Show when={props.managerBusy === 'start'} fallback={<Play size={15} />}><LoaderCircle size={15} class="spin" /></Show>
                {props.managerBusy === 'start' ? t('dash.starting') : t('dash.startMint')}
              </button>
            </Show>
            <Show when={props.status?.running}>
              <button class="primary-button" disabled={!!props.managerBusy || !props.status?.gameFound} onClick={() => void props.quickManager('play')} title={!props.status?.gameFound ? t('dash.gameMissing') : undefined}>
                <Show when={props.managerBusy === 'play'} fallback={<Gamepad2 size={15} />}><LoaderCircle size={15} class="spin" /></Show>
                {props.managerBusy === 'play' ? t('dash.opening') : t('dash.openGame')}
              </button>
            </Show>
            <button class="secondary-button" onClick={() => props.onTab('server')}><Server size={14} /> {t('nav.manageServer')}</button>
          </div>
          <div class="hero-chips">
            <span class={`status-pill ${props.status?.running ? 'is-online' : ''}`}><span class={`status-dot ${props.status?.running ? 'online' : ''}`} />{props.status?.running ? t('status.on') : props.status?.installed ? t('status.off') : t('status.uninstalled')}</span>
            <span class="hero-chip">v{props.status?.appVersion ?? '0.1.0'}</span>
            <Show when={online()}>{(a) => <span class="hero-chip hero-chip-live">{t('status.playing', { name: a().name || a().uid })}</span>}</Show>
          </div>
        </div>
        <div class="hero-visual" aria-hidden="true">
          <div class="hero-orbit" />
          <img src="/brand.webp" alt="" />
        </div>
      </section>

      <div class="stat-grid">
        <For each={stats()}>{(stat) => (
          <div class={`stat-card stat-${stat.tone}`}>
            <div class="stat-icon"><stat.icon size={18} /></div>
            <div class="stat-value">{formatNumber(stat.value)}</div>
            <div class="stat-label">{stat.label}</div>
            <div class="stat-hint">{stat.hint}</div>
          </div>
        )}</For>
      </div>

      <div class="dashboard-columns">
        <div class="dashboard-main">
          <section class="surface-card account-spotlight">
            <Show when={account()} fallback={
              <div class="empty-state compact">
                <Users size={28} />
                <h2>{t('dash.noSelected.title')}</h2>
                <p>{t('dash.noSelected.desc')}</p>
                <button class="primary-button" onClick={() => props.onTab('server')}>{t('dash.goServer')}</button>
              </div>
            }>
              {(a) => (
                <>
                  <div class="panel-heading">
                    <div><div class="eyebrow">{t('dash.activeAccount')}</div><h2 class="panel-title">{a().summary.name || t('account.unnamed')}</h2><p class="panel-subtitle">{a().summary.uid} · {a().summary.kind}</p></div>
                    <div class="heading-actions">
                      <Show when={a().summary.online}><span class="status-pill is-online"><span class="status-dot online" />{t('status.inGame')}</span></Show>
                      <button class="quiet-button" onClick={() => props.onTab('accounts')}>{t('dash.openAccount')} <ArrowUpRight size={14} /></button>
                    </div>
                  </div>
                  <div class="account-level-row">
                    <div>
                      <div class="kv-label">{t('dash.accountLevel')}</div>
                      <div class="level-number">{a().summary.level}<span>/ {maxLevel()}</span></div>
                    </div>
                    <div class="level-progress"><div class="progress-track"><div class="progress-fill" style={{ width: `${progress()}%` }} /></div><div class="progress-caption"><span>{t('dash.exp', { n: formatNumber(a().exp) })}</span><span>{t('dash.questsDone', { n: a().completedQuests })}</span></div></div>
                  </div>
                  <div class="character-strip">
                    <For each={a().characters.slice(0, 6)}>{(c) => (
                      <div class="character-peek" data-quality={metaQuality(props.meta, 'characters', c.id)} title={displayName(c)}>
                        <div class="character-peek-img"><Media src={metaIcon(props.meta, 'characters', c.id)} alt={displayName(c)} fallback={displayName(c).slice(0, 1)} /></div>
                        <span>{displayName(c)}</span>
                      </div>
                    )}</For>
                  </div>
                  <div class="spotlight-footer">
                    <div class="quiet-note"><Swords size={14} /> {t('dash.summaryLine', { chars: a().characters.length, items: a().items.length, forks: a().forks.length })}</div>
                    <button class="primary-button" onClick={() => props.onTab('gifts')}>{t('tab.gifts')} <ArrowRight size={14} /></button>
                  </div>
                </>
              )}
            </Show>
          </section>

          <Show when={props.accounts.length > 0}>
            <section class="surface-card accounts-brief">
              <div class="panel-heading">
                <div><div class="eyebrow">{t('dash.onThisPc')}</div><h2 class="panel-title">{t('dash.yourAccounts')}</h2></div>
                <span class="count-badge">{props.accounts.length}</span>
              </div>
              <div class="account-list">
                <For each={props.accounts.slice(0, 6)}>{(a) => (
                  <button class="account-line" onClick={() => props.onOpenAccount(a.uid)}>
                    <span class="account-line-avatar"><Users size={15} /></span>
                    <span class="account-line-main"><b>{a.name || t('account.unnamed')}</b><small>{t('dash.accountSub', { level: a.level, kind: a.kind, uid: a.uid })}</small></span>
                    <Show when={a.online}><span class="status-pill is-online"><span class="status-dot online" />{t('status.inGame')}</span></Show>
                    <ChevronRight size={15} />
                  </button>
                )}</For>
              </div>
            </section>
          </Show>
        </div>

        <aside class="dashboard-side">
          <section class="surface-card quick-panel">
            <div class="panel-heading">
              <div><div class="eyebrow">{t('dash.shortcuts')}</div><h2 class="panel-title">{t('dash.quickActions')}</h2></div>
              <div class="panel-icon"><Zap size={17} /></div>
            </div>
            <div class="quick-grid">
              <button class="quick-action" disabled={!!quickBusy() || !canAllCharacters()} onClick={() => void quick('characters')}>
                <span class="quick-action-icon"><Users size={17} /></span>
                <span><b>{t('dash.giveAllChars')}</b><small>{missingCharacters() ? t('dash.missingCount', { n: missingCharacters() }) : t('dash.nothingPending')}</small></span>
                <Show when={quickBusy() === 'characters'}><LoaderCircle size={15} class="spin" /></Show>
              </button>
              <button class="quick-action" disabled={!!quickBusy() || !canTeleports()} onClick={() => void quick('teleports')}>
                <span class="quick-action-icon"><Zap size={17} /></span>
                <span><b>{t('dash.openTeleports')}</b><small>{account() && props.catalog ? t('dash.ofTotal', { a: account()!.teleports, b: props.catalog!.teleports }) : t('dash.noData')}</small></span>
                <Show when={quickBusy() === 'teleports'}><LoaderCircle size={15} class="spin" /></Show>
              </button>
              <button class="quick-action" disabled={!!quickBusy() || !canMaxLevel()} onClick={() => void quick('level')}>
                <span class="quick-action-icon"><TrendingUp size={17} /></span>
                <span><b>{t('dash.maxAccount')}</b><small>{account() ? t('dash.levelArrow', { a: account()!.summary.level, b: maxLevel() }) : t('dash.noData')}</small></span>
                <Show when={quickBusy() === 'level'}><LoaderCircle size={15} class="spin" /></Show>
              </button>
              <button class="quick-action" disabled={!!quickBusy() || !canQuests()} onClick={() => void quick('quests')}>
                <span class="quick-action-icon"><ScrollText size={17} /></span>
                <span><b>{t('dash.finishQuests')}</b><small>{account() ? t('dash.inProgress', { n: account()!.quests.length }) : t('dash.noData')}</small></span>
                <Show when={quickBusy() === 'quests'}><LoaderCircle size={15} class="spin" /></Show>
              </button>
            </div>
            <Show when={!props.status?.running}>
              <div class="inline-hint"><Server size={14} /><span>{t('dash.startMintHint')}</span></div>
            </Show>
          </section>

          <section class="surface-card server-brief">
            <div class="panel-heading">
              <div><div class="eyebrow">{t('dash.infra')}</div><h2 class="panel-title">{t('dash.serverState')}</h2></div>
              <div class="panel-icon"><Server size={17} /></div>
            </div>
            <div class="status-grid">
              <div><span>{t('dash.server')}</span><b>{props.status?.running ? t('dash.online') : props.status?.installed ? t('dash.offline') : t('status.uninstalled')}</b></div>
              <div><span>{t('dash.gmApi')}</span><b>{props.gmStatus ? t('dash.active') : '—'}</b></div>
              <div><span>{t('dash.uptime')}</span><b>{formatUptime(props.gmStatus?.uptimeSeconds)}</b></div>
              <div><span>{t('status.inGame')}</span><b>{online()?.name || t('dash.nobody')}</b></div>
            </div>
            <div class="path-line" title={props.status?.dataDir}>{props.status?.dataDir || t('dash.unconfiguredDir')}</div>
            <button class="quiet-button server-link" onClick={() => props.onTab('server')}><Server size={14} /> {t('dash.manageServer')} <ArrowUpRight size={14} /></button>
          </section>
        </aside>
      </div>
    </div>
  );
}
