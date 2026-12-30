import { For, Show, createSignal } from 'solid-js';
import { ArrowRight, ArrowUpRight, ChevronRight, Gamepad2, LoaderCircle, Package, Play, ScrollText, Server, Sparkles, Swords, TrendingUp, Users, Zap } from 'lucide-solid';
import type { Account, Batch, Catalog, GmOperation, GmStatus, Status, Summary } from '../api';
import { displayName, formatNumber, formatUptime, metaIcon, metaQuality, type GameMeta } from '../game';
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
    { label: 'Cuentas', value: props.accounts.length, hint: online() ? '1 en partida' : 'en este PC', icon: Users, tone: 'cyan' },
    { label: 'Personajes', value: account()?.characters.length ?? 0, hint: props.catalog ? `de ${props.catalog.characters.length} disponibles` : 'inicia Mint para verlos', icon: Swords, tone: 'violet' },
    { label: 'Objetos', value: account()?.items.length ?? 0, hint: 'en la mochila', icon: Package, tone: 'amber' },
    { label: 'Armas', value: account()?.forks.length ?? 0, hint: 'en la armería', icon: Sparkles, tone: 'pink' },
  ];

  return (
    <div class="page dashboard-page">
      <section class="hero-card">
        <div class="hero-glow" />
        <div class="hero-copy">
          <div class="eyebrow"><span class="kicker-dot" />MINT CONTROL DECK</div>
          <h2>Todo Mint,<br /><em>en un solo lugar.</em></h2>
          <p>Administra el servidor, revisa tus personajes y entrega objetos sin salir de casa.</p>
          <div class="hero-actions">
            <Show when={!props.status?.installed}>
              <button class="primary-button" onClick={() => props.onTab('server')}><Server size={15} /> Instalar servidor</button>
            </Show>
            <Show when={props.status?.installed && !props.status?.running}>
              <button class="primary-button" disabled={!!props.managerBusy} onClick={() => void props.quickManager('start')}>
                <Show when={props.managerBusy === 'start'} fallback={<Play size={15} />}><LoaderCircle size={15} class="spin" /></Show>
                {props.managerBusy === 'start' ? 'Iniciando…' : 'Iniciar Mint'}
              </button>
            </Show>
            <Show when={props.status?.running}>
              <button class="primary-button" disabled={!!props.managerBusy || !props.status?.gameFound} onClick={() => void props.quickManager('play')} title={!props.status?.gameFound ? 'No se encontró NTEGlobalLauncher.exe' : undefined}>
                <Show when={props.managerBusy === 'play'} fallback={<Gamepad2 size={15} />}><LoaderCircle size={15} class="spin" /></Show>
                {props.managerBusy === 'play' ? 'Abriendo…' : 'Abrir el juego'}
              </button>
            </Show>
            <button class="secondary-button" onClick={() => props.onTab('server')}><Server size={14} /> Administrar servidor</button>
          </div>
          <div class="hero-chips">
            <span class={`status-pill ${props.status?.running ? 'is-online' : ''}`}><span class={`status-dot ${props.status?.running ? 'online' : ''}`} />{props.status?.running ? 'Mint encendido' : props.status?.installed ? 'Mint apagado' : 'Sin instalar'}</span>
            <span class="hero-chip">v{props.status?.appVersion ?? '0.1.0'}</span>
            <Show when={online()}>{(a) => <span class="hero-chip hero-chip-live">Jugando: {a().name || a().uid}</span>}</Show>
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
                <h2>Sin una cuenta seleccionada</h2>
                <p>Enciende Mint y entra una vez al juego; aquí verás el resumen de tu cuenta.</p>
                <button class="primary-button" onClick={() => props.onTab('server')}>Ir al servidor</button>
              </div>
            }>
              {(a) => (
                <>
                  <div class="panel-heading">
                    <div><div class="eyebrow">CUENTA ACTIVA</div><h2 class="panel-title">{a().summary.name || 'Sin nombre'}</h2><p class="panel-subtitle">{a().summary.uid} · {a().summary.kind}</p></div>
                    <div class="heading-actions">
                      <Show when={a().summary.online}><span class="status-pill is-online"><span class="status-dot online" />En partida</span></Show>
                      <button class="quiet-button" onClick={() => props.onTab('accounts')}>Abrir cuenta <ArrowUpRight size={14} /></button>
                    </div>
                  </div>
                  <div class="account-level-row">
                    <div>
                      <div class="kv-label">NIVEL DE CUENTA</div>
                      <div class="level-number">{a().summary.level}<span>/ {maxLevel()}</span></div>
                    </div>
                    <div class="level-progress"><div class="progress-track"><div class="progress-fill" style={{ width: `${progress()}%` }} /></div><div class="progress-caption"><span>{formatNumber(a().exp)} de experiencia</span><span>{a().completedQuests} misiones terminadas</span></div></div>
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
                    <div class="quiet-note"><Swords size={14} /> {a().characters.length} personajes <span>·</span> {a().items.length} objetos <span>·</span> {a().forks.length} armas</div>
                    <button class="primary-button" onClick={() => props.onTab('gifts')}>Dar y mejorar <ArrowRight size={14} /></button>
                  </div>
                </>
              )}
            </Show>
          </section>

          <Show when={props.accounts.length > 0}>
            <section class="surface-card accounts-brief">
              <div class="panel-heading">
                <div><div class="eyebrow">EN ESTE PC</div><h2 class="panel-title">Tus cuentas</h2></div>
                <span class="count-badge">{props.accounts.length}</span>
              </div>
              <div class="account-list">
                <For each={props.accounts.slice(0, 6)}>{(a) => (
                  <button class="account-line" onClick={() => props.onOpenAccount(a.uid)}>
                    <span class="account-line-avatar"><Users size={15} /></span>
                    <span class="account-line-main"><b>{a.name || 'Sin nombre'}</b><small>nivel {a.level} · {a.kind} · {a.uid}</small></span>
                    <Show when={a.online}><span class="status-pill is-online"><span class="status-dot online" />En partida</span></Show>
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
              <div><div class="eyebrow">ATAJOS</div><h2 class="panel-title">Acciones rápidas</h2></div>
              <div class="panel-icon"><Zap size={17} /></div>
            </div>
            <div class="quick-grid">
              <button class="quick-action" disabled={!!quickBusy() || !canAllCharacters()} onClick={() => void quick('characters')}>
                <span class="quick-action-icon"><Users size={17} /></span>
                <span><b>Dar todos los personajes</b><small>{missingCharacters() ? `${missingCharacters()} por conseguir` : 'Nada pendiente'}</small></span>
                <Show when={quickBusy() === 'characters'}><LoaderCircle size={15} class="spin" /></Show>
              </button>
              <button class="quick-action" disabled={!!quickBusy() || !canTeleports()} onClick={() => void quick('teleports')}>
                <span class="quick-action-icon"><Zap size={17} /></span>
                <span><b>Abrir teletransportes</b><small>{account() && props.catalog ? `${account()!.teleports} de ${props.catalog!.teleports}` : 'Sin datos'}</small></span>
                <Show when={quickBusy() === 'teleports'}><LoaderCircle size={15} class="spin" /></Show>
              </button>
              <button class="quick-action" disabled={!!quickBusy() || !canMaxLevel()} onClick={() => void quick('level')}>
                <span class="quick-action-icon"><TrendingUp size={17} /></span>
                <span><b>Subir cuenta al máximo</b><small>{account() ? `nivel ${account()!.summary.level} → ${maxLevel()}` : 'Sin datos'}</small></span>
                <Show when={quickBusy() === 'level'}><LoaderCircle size={15} class="spin" /></Show>
              </button>
              <button class="quick-action" disabled={!!quickBusy() || !canQuests()} onClick={() => void quick('quests')}>
                <span class="quick-action-icon"><ScrollText size={17} /></span>
                <span><b>Completar misiones</b><small>{account() ? `${account()!.quests.length} en curso` : 'Sin datos'}</small></span>
                <Show when={quickBusy() === 'quests'}><LoaderCircle size={15} class="spin" /></Show>
              </button>
            </div>
            <Show when={!props.status?.running}>
              <div class="inline-hint"><Server size={14} /><span>Enciende Mint para ejecutar estas acciones.</span></div>
            </Show>
          </section>

          <section class="surface-card server-brief">
            <div class="panel-heading">
              <div><div class="eyebrow">INFRAESTRUCTURA</div><h2 class="panel-title">Estado del servidor</h2></div>
              <div class="panel-icon"><Server size={17} /></div>
            </div>
            <div class="status-grid">
              <div><span>Servidor</span><b>{props.status?.running ? 'En línea' : props.status?.installed ? 'Apagado' : 'Sin instalar'}</b></div>
              <div><span>API GM</span><b>{props.gmStatus ? 'Activa' : '—'}</b></div>
              <div><span>Tiempo activo</span><b>{formatUptime(props.gmStatus?.uptimeSeconds)}</b></div>
              <div><span>En partida</span><b>{online()?.name || 'Nadie'}</b></div>
            </div>
            <div class="path-line" title={props.status?.dataDir}>{props.status?.dataDir || 'Carpeta sin configurar'}</div>
            <button class="quiet-button server-link" onClick={() => props.onTab('server')}><Server size={14} /> Gestionar servidor <ArrowUpRight size={14} /></button>
          </section>
        </aside>
      </div>
    </div>
  );
}
