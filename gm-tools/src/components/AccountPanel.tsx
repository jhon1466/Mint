import { For, Show, createEffect, createMemo, createSignal, on } from 'solid-js';
import { Check, Package, Search, Trash2, Users, X } from 'lucide-solid';
import { gm, type Account, type Batch, type Catalog, type Notify } from '../api';
import { CATEGORIES, categoryLabel, displayName, formatNumber, itemCategory, metaIcon, metaQuality, metaType, qualityLabel, qualityRank, type CategoryId, type GameMeta, type Quality } from '../game';
import { t } from '../i18n';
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
  c: Character; meta?: GameMeta; busy: boolean; maxLevel: number; maxBreakthrough: number; maxAwaken: number;
  applyLevel: (id: string, level: number) => Promise<boolean>;
  applyBreakthrough: (id: string, breakthrough: number) => Promise<boolean>;
  applyAwaken: (id: string, awaken: number) => Promise<boolean>;
}) {
  // What is being typed stays until it is applied; without it the field shows the saved value.
  const field = (saved: () => number, min: number, max: () => number, apply: (id: string, value: number) => Promise<boolean>) => {
    const [typed, setTyped] = createSignal<string>();
    const text = () => typed() ?? String(saved());
    const ready = () => {
      const value = Number(text());
      return text().trim() !== '' && Number.isInteger(value) && value >= min && value <= max() && value !== saved();
    };
    const submit = async (e: Event) => {
      e.preventDefault();
      if (ready() && await apply(props.c.id, Number(text()))) setTyped(undefined);
    };
    return { text, setTyped, ready, submit };
  };
  const level = field(() => props.c.level, 1, () => props.maxLevel, (id, value) => props.applyLevel(id, value));
  const breakthrough = field(() => props.c.breakthrough, 0, () => props.maxBreakthrough, (id, value) => props.applyBreakthrough(id, value));
  const awaken = field(() => props.c.awaken, 0, () => props.maxAwaken, (id, value) => props.applyAwaken(id, value));
  return (
    <article class="character-card" data-quality={metaQuality(props.meta, 'characters', props.c.id)}>
      <div class="character-art"><Media src={metaIcon(props.meta, 'characters', props.c.id)} alt={displayName(props.c)} fallback={displayName(props.c).slice(0, 1)} /></div>
      <div class="character-info">
        <div class="character-name">{displayName(props.c)}</div>
        <div class="character-id">{props.c.id}</div>
        <div class="character-tags">
          <span>{t('acc.breakthrough')} {props.c.breakthrough}/{props.maxBreakthrough}</span>
          <span>{t('acc.awaken')} {props.c.awaken}/{props.maxAwaken}</span>
        </div>
        <form class="level-form" onSubmit={(e) => void level.submit(e)}>
          <label class="sr-only" for={`level-${props.c.id}`}>{t('acc.level')} {displayName(props.c)}</label>
          <input id={`level-${props.c.id}`} class="input-field compact level-input" type="number" min="1" max={props.maxLevel} value={level.text()} onInput={(e) => level.setTyped(e.currentTarget.value)} />
          <button class="quiet-button compact" disabled={props.busy || !level.ready()}>{t('acc.level')}</button>
        </form>
        <form class="level-form" onSubmit={(e) => void breakthrough.submit(e)}>
          <label class="sr-only" for={`breakthrough-${props.c.id}`}>{t('acc.breakthrough')} {displayName(props.c)}</label>
          <input id={`breakthrough-${props.c.id}`} class="input-field compact level-input" type="number" min="0" max={props.maxBreakthrough} value={breakthrough.text()} onInput={(e) => breakthrough.setTyped(e.currentTarget.value)} />
          <button class="quiet-button compact" disabled={props.busy || !breakthrough.ready()}>{t('acc.breakthrough')}</button>
        </form>
        <form class="level-form" onSubmit={(e) => void awaken.submit(e)}>
          <label class="sr-only" for={`awaken-${props.c.id}`}>{t('acc.awaken')} {displayName(props.c)}</label>
          <input id={`awaken-${props.c.id}`} class="input-field compact level-input" type="number" min="0" max={props.maxAwaken} value={awaken.text()} onInput={(e) => awaken.setTyped(e.currentTarget.value)} />
          <button class="quiet-button compact" disabled={props.busy || !awaken.ready()}>{t('acc.awaken')}</button>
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

  const run = async <T,>(action: () => Promise<T>) => {
    setBusy(true);
    try { return await action(); } finally { setBusy(false); }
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

  const applyCharacter = (id: string, level: number) => run(() => props.order('character-level', { id, level }));
  const applyBreakthrough = (id: string, breakthrough: number) => run(() => props.order('character-breakthrough', { id, breakthrough }));
  const applyAwaken = (id: string, awaken: number) => run(() => props.order('character-awaken', { id, awaken }));

  const applyAllLevels = () => run(async () => {
    const target = Number(allLevel());
    if (!Number.isInteger(target) || target < 1 || target > maxCharacterLevel()) {
      props.notify(t('acc.invalidLevel', { max: maxCharacterLevel() }), true);
      return;
    }
    const operations = a().characters.filter((c) => c.level !== target).map((c) => ({ operation: 'character-level', body: { id: c.id, level: target } }));
    if (!operations.length) {
      props.notify(t('acc.alreadyLevel', { n: target }));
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

  // Cards go by id: a reload of the account updates them instead of drawing new ones, which would drop what is being typed.
  const characterIds = createMemo(() => characterRows().map((c) => `${uid()}/${c.id}`)); // another account has its own cards
  const characterById = createMemo(() => new Map(a().characters.map((c) => [`${uid()}/${c.id}`, c])));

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
  const ownerName = (fork: Fork) => fork.owner && fork.owner !== 'None' ? (a().characters.find((c) => c.id === fork.owner)?.name || fork.owner) : t('acc.unassigned');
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
            <div class="eyebrow">{t('acc.selected')}</div>
            <h2>{a().summary.name || t('account.unnamed')}</h2>
            <p>{uid()} <span>·</span> {a().summary.kind}</p>
          </div>
          <div class="account-banner-actions">
            <Show when={a().summary.online}><span class="status-pill is-online"><span class="status-dot online" />{t('status.inGame')}</span></Show>
            <Show when={asking()} fallback={
              <button class="danger-button subtle" disabled={busy() || a().summary.online} title={a().summary.online ? t('acc.closeBeforeDelete') : undefined} onClick={() => setAsking(true)}><Trash2 size={14} /> {t('acc.delete')}</button>
            }>
              <div class="confirm-inline">
                <span>{t('acc.deleteConfirm')}</span>
                <button class="danger-button compact" disabled={busy()} onClick={() => void removeAccount()}>{t('acc.deleteYes')}</button>
                <button class="quiet-button compact" onClick={() => setAsking(false)}>{t('acc.cancel')}</button>
              </div>
            </Show>
          </div>
        </div>
        <div class="account-banner-stats">
          <div class="banner-stat"><span>{t('acc.level')}</span><b>{a().summary.level}<small> / {maxRoleLevel()}</small></b></div>
          <div class="banner-stat"><span>{t('acc.exp')}</span><b>{formatNumber(a().exp)}</b></div>
          <div class="banner-stat"><span>{t('acc.characters')}</span><b>{a().characters.length}</b></div>
          <div class="banner-stat"><span>{t('acc.vehicles')}</span><b>{a().vehicles.length}</b></div>
          <div class="banner-stat"><span>{t('acc.fashions')}</span><b>{a().fashions.length}</b></div>
          <div class="banner-stat"><span>{t('acc.quests')}</span><b>{a().completedQuests}</b></div>
          <div class="banner-stat"><span>{t('acc.teleports')}</span><b>{a().teleports}<small> / {props.catalog?.teleports ?? '—'}</small></b></div>
          <div class="banner-progress"><div class="progress-track"><div class="progress-fill" style={{ width: `${Math.min(100, (a().summary.level / maxRoleLevel()) * 100)}%` }} /></div></div>
        </div>
      </section>

      <div class="section-tabs" role="tablist" aria-label={t('acc.contentAria')}>
        <button class={`section-tab ${section() === 'characters' ? 'is-active' : ''}`} role="tab" aria-selected={section() === 'characters'} onClick={() => setSection('characters')}>{t('acc.characters')} <span>{a().characters.length}</span></button>
        <button class={`section-tab ${section() === 'items' ? 'is-active' : ''}`} role="tab" aria-selected={section() === 'items'} onClick={() => setSection('items')}>{t('acc.items')} <span>{a().items.length}</span></button>
        <button class={`section-tab ${section() === 'forks' ? 'is-active' : ''}`} role="tab" aria-selected={section() === 'forks'} onClick={() => setSection('forks')}>{t('acc.forks')} <span>{a().forks.length}</span></button>
        <button class={`section-tab ${section() === 'quests' ? 'is-active' : ''}`} role="tab" aria-selected={section() === 'quests'} onClick={() => setSection('quests')}>{t('acc.quests')} <span>{a().quests.length}</span></button>
      </div>

      <Show when={section() === 'characters'}>
        <section class="surface-card content-card">
          <div class="content-heading">
            <div><h3>{t('acc.characters')}</h3><p>{t('acc.charsDesc', { n: a().characters.length })}</p></div>
            <div class="batch-control">
              <label class="inline-label">{t('acc.levelAll')}<input class="input-field compact" type="number" min="1" max={maxCharacterLevel()} placeholder="1–80" value={allLevel()} onInput={(e) => setAllLevel(e.currentTarget.value)} /></label>
              <button class="quiet-button" disabled={busy() || !allLevel()} onClick={() => void applyAllLevels()}><Check size={14} /> {t('acc.applyAll')}</button>
            </div>
          </div>
          <div class="toolbar">
            <label class="search-box"><Search size={15} /><input placeholder={t('acc.searchChar')} value={query()} onInput={(e) => setQuery(e.currentTarget.value)} /><Show when={query()}><button type="button" onClick={() => setQuery('')} aria-label={t('acc.clearSearch')}><X size={14} /></button></Show></label>
            <span class="result-count">{t('dash.ofTotal', { a: characterRows().length, b: a().characters.length })}</span>
          </div>
          <Show when={characterRows().length} fallback={<div class="inline-empty"><Users size={20} />{t('acc.noChars')}</div>}>
            <div class="character-grid">
              <For each={characterIds()}>{(key) => {
                const c = createMemo<Character>((last) => characterById().get(key) ?? last!); // the card may outlive its character for an instant
                const info = () => props.catalog?.characters.find((x) => x.id === c().id);
                return <CharacterCard c={c()} meta={props.meta} busy={busy()} maxLevel={maxCharacterLevel()} maxBreakthrough={info()?.maxBreakthrough ?? 6} maxAwaken={info()?.maxAwaken ?? 6}
                  applyLevel={applyCharacter} applyBreakthrough={applyBreakthrough} applyAwaken={applyAwaken} />;
              }}</For>
            </div>
          </Show>
        </section>
      </Show>

      <Show when={section() === 'items'}>
        <section class="surface-card content-card">
          <div class="content-heading">
            <div><h3>{t('acc.items')}</h3><p>{t('acc.itemsDesc')}</p></div>
            <span class="result-count">{t('dash.ofTotal', { a: itemRows().length, b: a().items.length })}</span>
          </div>
          <div class="toolbar">
            <label class="search-box"><Search size={15} /><input placeholder={t('acc.searchItem')} value={query()} onInput={(e) => setQuery(e.currentTarget.value)} /><Show when={query()}><button type="button" onClick={() => setQuery('')} aria-label={t('acc.clearSearch')}><X size={14} /></button></Show></label>
            <label class="select-label">{t('acc.quality')}<select class="input-field compact" value={quality()} onChange={(e) => setQuality(e.currentTarget.value as Quality | 'all')}>
              <For each={qualityOptions}>{(q) => <option value={q}>{q === 'all' ? t('acc.allQualities') : qualityLabel(q)}</option>}</For>
            </select></label>
          </div>
          <div class="chip-row">
            <For each={CATEGORIES}>{(entry) => (
              <button class={`filter-chip ${category() === entry.id ? 'is-active' : ''}`} onClick={() => setCategory(entry.id)}>{categoryLabel(entry.id)}</button>
            )}</For>
          </div>
          <Show when={itemRows().length} fallback={<div class="inline-empty"><Package size={20} />{t('acc.noItems')}</div>}>
            <div class="inventory-grid">
              <For each={visibleItems()}>{(item) => (
                <article class="inventory-card" data-quality={item.quality}>
                  <div class="inventory-art"><Media src={metaIcon(props.meta, 'items', item.id)} alt={displayName(item)} fallback={displayName(item).slice(0, 1)} /></div>
                  <div class="inventory-info"><b title={displayName(item)}>{displayName(item)}</b><small>{item.id} <span>·</span> {categoryLabel(itemCategory(item.type))}</small></div>
                  <div class="inventory-amount">×{formatNumber(item.amount)}</div>
                  <button class="inventory-remove" title={t('acc.removeAll')} aria-label={`${t('acc.removeAll')} ${displayName(item)}`} disabled={busy()} onClick={() => void run(() => props.order('remove-item', { id: item.id, amount: item.amount }))}><Trash2 size={14} /></button>
                </article>
              )}</For>
            </div>
            <Show when={itemRows().length > itemLimit()}><div class="load-more"><button class="secondary-button" onClick={() => setItemLimit((n) => n + ITEM_PAGE)}>{t('acc.showMore', { n: itemRows().length - itemLimit() })}</button></div></Show>
          </Show>
        </section>
      </Show>

      <Show when={section() === 'forks'}>
        <section class="surface-card content-card">
          <div class="content-heading">
            <div><h3>{t('acc.forks')}</h3><p>{t('acc.forksDesc')}</p></div>
            <span class="result-count">{t('dash.ofTotal', { a: forkRows().length, b: a().forks.length })}</span>
          </div>
          <div class="toolbar">
            <label class="search-box"><Search size={15} /><input placeholder={t('acc.searchFork')} value={query()} onInput={(e) => setQuery(e.currentTarget.value)} /><Show when={query()}><button type="button" onClick={() => setQuery('')} aria-label={t('acc.clearSearch')}><X size={14} /></button></Show></label>
          </div>
          <Show when={forkRows().length} fallback={<div class="inline-empty">{t('acc.noForks')}</div>}>
            <div class="fork-grid">
              <For each={forkRows()}>{(fork) => (
                <article class="fork-card" data-quality={metaQuality(props.meta, 'forks', fork.id)}>
                  <div class="fork-art"><Media src={metaIcon(props.meta, 'forks', fork.id)} alt={displayName(fork)} fallback={displayName(fork).slice(0, 1)} /></div>
                  <div class="fork-info"><b>{displayName(fork)}</b><small>{fork.id} · {t('acc.levelShort', { n: fork.level })}</small><span>{ownerName(fork)}</span></div>
                </article>
              )}</For>
            </div>
          </Show>
        </section>
      </Show>

      <Show when={section() === 'quests'}>
        <section class="surface-card content-card">
          <div class="content-heading">
            <div><h3>{t('acc.questsTitle')}</h3><p>{t('acc.questsDesc')}</p></div>
            <Show when={a().quests.length} fallback={null}>
              <Show when={confirmAllQuests()} fallback={
                <button class="quiet-button" disabled={busy()} onClick={() => setConfirmAllQuests(true)}><Check size={14} /> {t('acc.completeAll', { n: a().quests.length })}</button>
              }>
                <div class="confirm-inline"><span>{t('acc.completeAllConfirm', { n: a().quests.length })}</span><button class="quiet-button compact" disabled={busy()} onClick={() => void finishAllQuests()}>{t('acc.completeYes')}</button><button class="quiet-button compact" onClick={() => setConfirmAllQuests(false)}>{t('acc.cancel')}</button></div>
              </Show>
            </Show>
          </div>
          <Show when={a().quests.length} fallback={<div class="inline-empty"><Check size={20} />{t('acc.noQuests')}</div>}>
            <div class="quest-list">
              <For each={a().quests}>{(quest) => (
                <div class="quest-row"><span class="quest-id">{quest.id}</span><Show when={quest.tracked}><span class="tracked-badge">{t('acc.tracked')}</span></Show><button class="quiet-button compact" disabled={busy()} onClick={() => void run(() => props.order('finish-quest', { id: quest.id }))}>{t('acc.complete')}</button></div>
              )}</For>
            </div>
          </Show>
        </section>
      </Show>
    </div>
  );
}
