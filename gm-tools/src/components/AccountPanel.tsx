import { For, Show, createEffect, createMemo, createSignal, on } from 'solid-js';
import { Check, Package, Search, Trash2, Users, X } from 'lucide-solid';
import { gm, type Account, type Batch, type Catalog, type Notify } from '../api';
import { CATEGORIES, QUALITY_LABEL, categoryLabel, displayName, formatNumber, itemCategory, metaIcon, metaQuality, metaType, qualityRank, type CategoryId, type GameMeta, type Quality } from '../game';
import Media from './Media';

type Section = 'characters' | 'items' | 'forks' | 'quests';
type Character = Account['characters'][number];
type Fork = Account['forks'][number];

type Props = {
  account: Account;
  catalog?: Catalog;
  meta?: GameMeta;
  notify: Notify;
  reload: () => Promise<void>;
  order: (operation: string, body?: object) => Promise<boolean>;
  batch: Batch;
};

const ITEM_PAGE = 120;

function CharacterCard(props: {
  c: Character; meta?: GameMeta; busy: boolean; maxBreakthrough: number; maxAwaken: number;
  applyLevel: (id: string, level: number) => Promise<void>;
  applyBreakthrough: (id: string, breakthrough: number) => Promise<void>;
  applyAwaken: (id: string, awaken: number) => Promise<void>;
}) {
  const [level, setLevel] = createSignal(String(props.c.level));
  const [breakthrough, setBreakthrough] = createSignal(String(props.c.breakthrough));
  const [awaken, setAwaken] = createSignal(String(props.c.awaken));
  createEffect(on(() => props.c.level, (value) => setLevel(String(value))));
  createEffect(on(() => props.c.breakthrough, (value) => setBreakthrough(String(value))));
  createEffect(on(() => props.c.awaken, (value) => setAwaken(String(value))));
  const change = (e: Event) => {
    e.preventDefault();
    const value = Number(level());
    if (Number.isInteger(value) && value > 0 && value !== props.c.level) void props.applyLevel(props.c.id, value);
  };
  const changeBreakthrough = (e: Event) => {
    e.preventDefault();
    const value = Number(breakthrough());
    if (Number.isInteger(value) && value >= 0 && value <= props.maxBreakthrough && value !== props.c.breakthrough) void props.applyBreakthrough(props.c.id, value);
  };
  const changeAwaken = (e: Event) => {
    e.preventDefault();
    const value = Number(awaken());
    if (Number.isInteger(value) && value >= 0 && value <= props.maxAwaken && value !== props.c.awaken) void props.applyAwaken(props.c.id, value);
  };
  return (
    <article class="character-card" data-quality={metaQuality(props.meta, 'characters', props.c.id)}>
      <div class="character-art"><Media src={metaIcon(props.meta, 'characters', props.c.id)} alt={displayName(props.c)} fallback={displayName(props.c).slice(0, 1)} /></div>
      <div class="character-info">
        <div class="character-name">{displayName(props.c)}</div>
        <div class="character-id">{props.c.id}</div>
        <div class="character-tags">
          <span>Ruptura {props.c.breakthrough}/{props.maxBreakthrough}</span>
          <span>Despertar {props.c.awaken}/{props.maxAwaken}</span>
        </div>
        <form class="level-form" onSubmit={change}>
          <label class="sr-only" for={`level-${props.c.id}`}>Nivel de {displayName(props.c)}</label>
          <input id={`level-${props.c.id}`} class="input-field compact level-input" type="number" min="1" value={level()} onInput={(e) => setLevel(e.currentTarget.value)} />
          <button class="quiet-button compact" disabled={props.busy || !Number(level()) || Number(level()) === props.c.level}>Nivel</button>
        </form>
        <form class="level-form" onSubmit={changeBreakthrough}>
          <label class="sr-only" for={`breakthrough-${props.c.id}`}>Ruptura de {displayName(props.c)}</label>
          <input id={`breakthrough-${props.c.id}`} class="input-field compact level-input" type="number" min="0" max={props.maxBreakthrough} value={breakthrough()} onInput={(e) => setBreakthrough(e.currentTarget.value)} />
          <button class="quiet-button compact" disabled={props.busy || !Number.isInteger(Number(breakthrough())) || Number(breakthrough()) < 0 || Number(breakthrough()) > props.maxBreakthrough || Number(breakthrough()) === props.c.breakthrough}>Ruptura</button>
        </form>
        <form class="level-form" onSubmit={changeAwaken}>
          <label class="sr-only" for={`awaken-${props.c.id}`}>Despertar de {displayName(props.c)}</label>
          <input id={`awaken-${props.c.id}`} class="input-field compact level-input" type="number" min="0" max={props.maxAwaken} value={awaken()} onInput={(e) => setAwaken(e.currentTarget.value)} />
          <button class="quiet-button compact" disabled={props.busy || !Number.isInteger(Number(awaken())) || Number(awaken()) < 0 || Number(awaken()) > props.maxAwaken || Number(awaken()) === props.c.awaken}>Despertar</button>
        </form>
      </div>
    </article>
  );
}

export default function AccountPanel(props: Props) {
  const [section, setSection] = createSignal<Section>('characters');
  const [query, setQuery] = createSignal('');
  const [category, setCategory] = createSignal<CategoryId>('all');
  const [quality, setQuality] = createSignal<Quality | 'all'>('all');
  const [itemLimit, setItemLimit] = createSignal(ITEM_PAGE);
  const [busy, setBusy] = createSignal(false);
  const [asking, setAsking] = createSignal(false);
  const [confirmAllQuests, setConfirmAllQuests] = createSignal(false);
  const [allLevel, setAllLevel] = createSignal('');
  const a = () => props.account;
  const uid = () => a().summary.uid;
  const maxRoleLevel = () => props.catalog?.maxRoleLevel ?? 60;
  const maxCharacterLevel = () => props.meta?.maxCharacterLevel ?? 80;
  const needle = () => query().trim().toLowerCase();

  const run = async (action: () => Promise<unknown>) => {
    setBusy(true);
    try { await action(); } finally { setBusy(false); }
  };

  createEffect(on(section, () => {
    setQuery('');
    setCategory('all');
    setQuality('all');
    setItemLimit(ITEM_PAGE);
    setConfirmAllQuests(false);
  }));
  createEffect(on([query, category, quality], () => setItemLimit(ITEM_PAGE), { defer: true }));

  const removeAccount = () => run(async () => {
    try {
      const done = await gm<{ message: string }>('DELETE', `accounts/${uid()}`);
      props.notify(done.message);
    } catch (e) { props.notify(String(e), true); }
    setAsking(false);
    await props.reload();
  });

  const applyCharacter = (id: string, level: number) => run(async () => { await props.order('character-level', { id, level }); });
  const applyBreakthrough = (id: string, breakthrough: number) => run(async () => { await props.order('character-breakthrough', { id, breakthrough }); });
  const applyAwaken = (id: string, awaken: number) => run(async () => { await props.order('character-awaken', { id, awaken }); });

  const applyAllLevels = () => run(async () => {
    const target = Number(allLevel());
    if (!Number.isInteger(target) || target < 1 || target > maxCharacterLevel()) {
      props.notify(`Elige un nivel entre 1 y ${maxCharacterLevel()}.`, true);
      return;
    }
    const operations = a().characters.filter((c) => c.level !== target).map((c) => ({ operation: 'character-level', body: { id: c.id, level: target } }));
    if (!operations.length) {
      props.notify(`Todos los personajes ya están en nivel ${target}.`);
      return;
    }
    await props.batch(operations);
  });

  const finishAllQuests = () => run(async () => {
    const operations = a().quests.map((q) => ({ operation: 'finish-quest', body: { id: q.id } }));
    if (!operations.length) return;
    await props.batch(operations);
    setConfirmAllQuests(false);
  });

  const characterRows = createMemo(() => {
    const filter = needle();
    return a().characters
      .filter((c) => !filter || `${displayName(c)} ${c.id}`.toLowerCase().includes(filter))
      .sort((x, y) => y.level - x.level || displayName(x).localeCompare(displayName(y)));
  });

  const catalogById = createMemo(() => new Map((props.catalog?.items ?? []).map((item) => [item.id, item])));
  const inventoryRows = createMemo(() => a().items.map((item) => {
    const type = metaType(props.meta, item.id) ?? catalogById().get(item.id)?.type ?? '';
    return { ...item, type, quality: metaQuality(props.meta, 'items', item.id) };
  }));
  const itemRows = createMemo(() => {
    const filter = needle();
    return inventoryRows()
      .filter((item) => !filter || `${displayName(item)} ${item.id}`.toLowerCase().includes(filter))
      .filter((item) => category() === 'all' || itemCategory(item.type) === category())
      .filter((item) => quality() === 'all' || item.quality === quality())
      .sort((x, y) => qualityRank(y.quality) - qualityRank(x.quality) || displayName(x).localeCompare(displayName(y)));
  });
  const visibleItems = () => itemRows().slice(0, itemLimit());

  const forkRows = createMemo(() => {
    const filter = needle();
    return a().forks
      .filter((f) => !filter || `${displayName(f)} ${f.id} ${f.owner ?? ''}`.toLowerCase().includes(filter))
      .sort((x, y) => y.level - x.level || (x.serial - y.serial));
  });
  const ownerName = (fork: Fork) => fork.owner && fork.owner !== 'None' ? (a().characters.find((c) => c.id === fork.owner)?.name || fork.owner) : 'Sin asignar';
  const qualityOptions: (Quality | 'all')[] = ['all', 'red', 'orange', 'purple', 'blue', 'green', 'white'];

  return (
    <div class="page account-page">
      <section class="surface-card account-banner">
        <div class="account-banner-main">
          <div class="account-avatars">
            <For each={a().characters.slice(0, 4)}>{(c) => (
              <div class="account-avatar" data-quality={metaQuality(props.meta, 'characters', c.id)}><Media src={metaIcon(props.meta, 'characters', c.id)} alt={displayName(c)} fallback={displayName(c).slice(0, 1)} /></div>
            )}</For>
            <Show when={a().characters.length === 0}><div class="account-avatar"><img src="/brand.webp" alt="" /></div></Show>
          </div>
          <div class="account-title">
            <div class="eyebrow">CUENTA SELECCIONADA</div>
            <h2>{a().summary.name || 'Sin nombre'}</h2>
            <p>{uid()} <span>·</span> {a().summary.kind}</p>
          </div>
          <div class="account-banner-actions">
            <Show when={a().summary.online}><span class="status-pill is-online"><span class="status-dot online" />En partida</span></Show>
            <Show when={asking()} fallback={
              <button class="danger-button subtle" disabled={busy() || a().summary.online} title={a().summary.online ? 'Cierra el juego antes de borrarla' : undefined} onClick={() => setAsking(true)}><Trash2 size={14} /> Borrar cuenta</button>
            }>
              <div class="confirm-inline">
                <span>¿Borrar esta cuenta? Se guarda una copia.</span>
                <button class="danger-button compact" disabled={busy()} onClick={() => void removeAccount()}>Sí, borrar</button>
                <button class="quiet-button compact" onClick={() => setAsking(false)}>Cancelar</button>
              </div>
            </Show>
          </div>
        </div>
        <div class="account-banner-stats">
          <div class="banner-stat"><span>Nivel</span><b>{a().summary.level}<small> / {maxRoleLevel()}</small></b></div>
          <div class="banner-stat"><span>Experiencia</span><b>{formatNumber(a().exp)}</b></div>
          <div class="banner-stat"><span>Personajes</span><b>{a().characters.length}</b></div>
          <div class="banner-stat"><span>Vehículos</span><b>{a().vehicles.length}</b></div>
          <div class="banner-stat"><span>Trajes</span><b>{a().fashions.length}</b></div>
          <div class="banner-stat"><span>Misiones</span><b>{a().completedQuests}</b></div>
          <div class="banner-stat"><span>Teletransportes</span><b>{a().teleports}<small> / {props.catalog?.teleports ?? '—'}</small></b></div>
          <div class="banner-progress"><div class="progress-track"><div class="progress-fill" style={{ width: `${Math.min(100, (a().summary.level / maxRoleLevel()) * 100)}%` }} /></div></div>
        </div>
      </section>

      <div class="section-tabs" role="tablist" aria-label="Contenido de la cuenta">
        <button class={`section-tab ${section() === 'characters' ? 'is-active' : ''}`} role="tab" aria-selected={section() === 'characters'} onClick={() => setSection('characters')}>Personajes <span>{a().characters.length}</span></button>
        <button class={`section-tab ${section() === 'items' ? 'is-active' : ''}`} role="tab" aria-selected={section() === 'items'} onClick={() => setSection('items')}>Objetos <span>{a().items.length}</span></button>
        <button class={`section-tab ${section() === 'forks' ? 'is-active' : ''}`} role="tab" aria-selected={section() === 'forks'} onClick={() => setSection('forks')}>Armas <span>{a().forks.length}</span></button>
        <button class={`section-tab ${section() === 'quests' ? 'is-active' : ''}`} role="tab" aria-selected={section() === 'quests'} onClick={() => setSection('quests')}>Misiones <span>{a().quests.length}</span></button>
      </div>

      <Show when={section() === 'characters'}>
        <section class="surface-card content-card">
          <div class="content-heading">
            <div><h3>Personajes</h3><p>Los {a().characters.length} personajes de la cuenta, con su nivel actual.</p></div>
            <div class="batch-control">
              <label class="inline-label">Nivel para todos<input class="input-field compact" type="number" min="1" max={maxCharacterLevel()} placeholder="1–80" value={allLevel()} onInput={(e) => setAllLevel(e.currentTarget.value)} /></label>
              <button class="quiet-button" disabled={busy() || !allLevel()} onClick={() => void applyAllLevels()}><Check size={14} /> Aplicar a todos</button>
            </div>
          </div>
          <div class="toolbar">
            <label class="search-box"><Search size={15} /><input placeholder="Buscar personaje…" value={query()} onInput={(e) => setQuery(e.currentTarget.value)} /><Show when={query()}><button type="button" onClick={() => setQuery('')} aria-label="Limpiar búsqueda"><X size={14} /></button></Show></label>
            <span class="result-count">{characterRows().length} de {a().characters.length}</span>
          </div>
          <Show when={characterRows().length} fallback={<div class="inline-empty"><Users size={20} />No hay personajes que coincidan.</div>}>
            <div class="character-grid">
              <For each={characterRows()}>{(c) => {
                const info = () => props.catalog?.characters.find((x) => x.id === c.id);
                return <CharacterCard c={c} meta={props.meta} busy={busy()} maxBreakthrough={info()?.maxBreakthrough ?? 6} maxAwaken={info()?.maxAwaken ?? 6}
                  applyLevel={applyCharacter} applyBreakthrough={applyBreakthrough} applyAwaken={applyAwaken} />;
              }}</For>
            </div>
          </Show>
        </section>
      </Show>

      <Show when={section() === 'items'}>
        <section class="surface-card content-card">
          <div class="content-heading">
            <div><h3>Objetos</h3><p>Lo que hay en la mochila. Filtra por categoría o calidad para encontrarlo antes.</p></div>
            <span class="result-count">{itemRows().length} de {a().items.length}</span>
          </div>
          <div class="toolbar">
            <label class="search-box"><Search size={15} /><input placeholder="Buscar objeto por nombre o ID…" value={query()} onInput={(e) => setQuery(e.currentTarget.value)} /><Show when={query()}><button type="button" onClick={() => setQuery('')} aria-label="Limpiar búsqueda"><X size={14} /></button></Show></label>
            <label class="select-label">Calidad<select class="input-field compact" value={quality()} onChange={(e) => setQuality(e.currentTarget.value as Quality | 'all')}>
              <For each={qualityOptions}>{(q) => <option value={q}>{q === 'all' ? 'Todas' : QUALITY_LABEL[q]}</option>}</For>
            </select></label>
          </div>
          <div class="chip-row">
            <For each={CATEGORIES}>{(entry) => (
              <button class={`filter-chip ${category() === entry.id ? 'is-active' : ''}`} onClick={() => setCategory(entry.id)}>{entry.label}</button>
            )}</For>
          </div>
          <Show when={itemRows().length} fallback={<div class="inline-empty"><Package size={20} />No hay objetos con esos filtros.</div>}>
            <div class="inventory-grid">
              <For each={visibleItems()}>{(item) => (
                <article class="inventory-card" data-quality={item.quality}>
                  <div class="inventory-art"><Media src={metaIcon(props.meta, 'items', item.id)} alt={displayName(item)} fallback={displayName(item).slice(0, 1)} /></div>
                  <div class="inventory-info"><b title={displayName(item)}>{displayName(item)}</b><small>{item.id} <span>·</span> {categoryLabel(itemCategory(item.type))}</small></div>
                  <div class="inventory-amount">×{formatNumber(item.amount)}</div>
                  <button class="inventory-remove" title="Quitar todo" aria-label={`Quitar ${displayName(item)}`} disabled={busy()} onClick={() => void run(() => props.order('remove-item', { id: item.id, amount: item.amount }))}><Trash2 size={14} /></button>
                </article>
              )}</For>
            </div>
            <Show when={itemRows().length > itemLimit()}><div class="load-more"><button class="secondary-button" onClick={() => setItemLimit((n) => n + ITEM_PAGE)}>Mostrar más ({itemRows().length - itemLimit()})</button></div></Show>
          </Show>
        </section>
      </Show>

      <Show when={section() === 'forks'}>
        <section class="surface-card content-card">
          <div class="content-heading">
            <div><h3>Armas</h3><p>Las armas de la cuenta y quién las lleva.</p></div>
            <span class="result-count">{forkRows().length} de {a().forks.length}</span>
          </div>
          <div class="toolbar">
            <label class="search-box"><Search size={15} /><input placeholder="Buscar arma…" value={query()} onInput={(e) => setQuery(e.currentTarget.value)} /><Show when={query()}><button type="button" onClick={() => setQuery('')} aria-label="Limpiar búsqueda"><X size={14} /></button></Show></label>
          </div>
          <Show when={forkRows().length} fallback={<div class="inline-empty">No hay armas que coincidan.</div>}>
            <div class="fork-grid">
              <For each={forkRows()}>{(fork) => (
                <article class="fork-card" data-quality={metaQuality(props.meta, 'forks', fork.id)}>
                  <div class="fork-art"><Media src={metaIcon(props.meta, 'forks', fork.id)} alt={displayName(fork)} fallback={displayName(fork).slice(0, 1)} /></div>
                  <div class="fork-info"><b>{displayName(fork)}</b><small>{fork.id} · nivel {fork.level}</small><span>{ownerName(fork)}</span></div>
                </article>
              )}</For>
            </div>
          </Show>
        </section>
      </Show>

      <Show when={section() === 'quests'}>
        <section class="surface-card content-card">
          <div class="content-heading">
            <div><h3>Misiones en curso</h3><p>Completar una misión entrega su recompensa y pasa a la siguiente.</p></div>
            <Show when={a().quests.length} fallback={null}>
              <Show when={confirmAllQuests()} fallback={
                <button class="quiet-button" disabled={busy()} onClick={() => setConfirmAllQuests(true)}><Check size={14} /> Completar todas ({a().quests.length})</button>
              }>
                <div class="confirm-inline"><span>¿Completar las {a().quests.length} misiones en curso?</span><button class="quiet-button compact" disabled={busy()} onClick={() => void finishAllQuests()}>Sí, completar</button><button class="quiet-button compact" onClick={() => setConfirmAllQuests(false)}>Cancelar</button></div>
              </Show>
            </Show>
          </div>
          <Show when={a().quests.length} fallback={<div class="inline-empty"><Check size={20} />No hay misiones en curso.</div>}>
            <div class="quest-list">
              <For each={a().quests}>{(quest) => (
                <div class="quest-row"><span class="quest-id">{quest.id}</span><Show when={quest.tracked}><span class="tracked-badge">Rastreada</span></Show><button class="quiet-button compact" disabled={busy()} onClick={() => void run(() => props.order('finish-quest', { id: quest.id }))}>Completar</button></div>
              )}</For>
            </div>
          </Show>
        </section>
      </Show>
    </div>
  );
}
