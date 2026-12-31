import { For, Show, createEffect, createMemo, createSignal, on } from 'solid-js';
import { Check, Package, Search, Trash2, Users, X } from 'lucide-solid';
import { gm, type Account, type Batch, type Catalog, type Mission, type Notify } from '../api';
import { CATEGORIES, categoryLabel, displayName, formatNumber, itemCategory, metaIcon, metaQuality, metaType, qualityLabel, qualityRank, type CategoryId, type GameMeta, type Quality } from '../game';
import { t, type MessageKey } from '../i18n';
import { elementIcon, elementOf, useGear } from '../gear';
import CharacterCard, { MissingCard, type Character } from './CharacterCard';
import { guideOf } from '../planner';
import CharacterSheet from './CharacterSheet';
import Media from './Media';

type Section = 'characters' | 'items' | 'quests';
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
  const uid = createMemo(() => a().summary.uid); // a memo: a reload of the same account is not another account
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

  const missions = createMemo(() => (props.catalog?.missions ?? []).map((m) => ({ ...m, state: a().missions?.[m.id] ?? 'none' })));
  const missionsDone = () => missions().filter((m) => m.state === 'done').length;
  const [missionFilter, setMissionFilter] = createSignal('story');
  const inFilter = (m: { kind: string; state: string }, filter: string) => filter === 'done' || filter === 'doing' ? m.state === filter : m.kind === filter;
  const playable = (m: Mission) => (m.played ? 'played' : m.doubts.length || !m.reachable ? 'doubt' : 'untested');
  const finishAllQuests = () => run(async () => {
    const operations = a().quests.map((q) => ({ operation: 'finish-quest', body: { id: q.id } }));
    if (!operations.length) return;
    await props.batch(operations);
    setConfirmAllQuests(false);
  });

  const gear = useGear();
  const [owned, setOwned] = createSignal<'owned' | 'all' | 'missing'>('owned');
  const [element, setElement] = createSignal('');
  const [opened, setOpened] = createSignal<string>();
  createEffect(on(uid, () => setOpened(undefined), { defer: true }));
  const limits = (id: string) => {
    const info = props.catalog?.characters.find((c) => c.id === id);
    return { breakthrough: info?.maxBreakthrough ?? 6, awaken: info?.maxAwaken ?? 6 };
  };
  const forkOf = (id: string) => a().forks.find((f) => f.owner === id);
  // The other protagonist cannot be given: the account chose its own.
  const missing = createMemo(() => (props.catalog?.characters ?? []).filter((c) => !c.protagonist && !a().characters.some((o) => o.id === c.id)));
  const missingRows = createMemo(() => {
    const filter = needle();
    if (owned() === 'owned') return [];
    return missing()
      .filter((c) => !element() || elementOf(c.id) === element())
      .filter((c) => !filter || `${displayName(c)} ${c.id}`.toLowerCase().includes(filter));
  });
  const shown = () => characterRows().length + missingRows().length;

  const characterRows = createMemo(() => {
    const filter = needle();
    if (owned() === 'missing') return [];
    return a().characters
      .filter((c) => !element() || elementOf(c.id) === element())
      .filter((c) => !filter || `${displayName(c)} ${c.id}`.toLowerCase().includes(filter))
      .sort((x, y) => y.level - x.level || displayName(x).localeCompare(displayName(y)));
  });

  // Cards go by id: a reload of the account updates them instead of drawing new ones, which would drop what is being typed.
  const characterIds = createMemo(() => characterRows().map((c) => `${uid()}/${c.id}`)); // another account has its own cards
  const openedCharacter = () => a().characters.find((c) => c.id === opened());
  const move = (step: number) => {
    const rows = characterRows().length ? characterRows() : a().characters;
    const at = rows.findIndex((c) => c.id === opened());
    setOpened(rows[(Math.max(at, 0) + step + rows.length) % rows.length].id);
  };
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
          <Show when={missions().length}><div class="banner-stat"><span>{t('acc.quests')}</span><b>{missionsDone()}<small> / {missions().length}</small></b></div></Show>
          <div class="banner-stat"><span>{t('acc.teleports')}</span><b>{a().teleports}<small> / {props.catalog?.teleports ?? '—'}</small></b></div>
          <div class="banner-progress"><div class="progress-track"><div class="progress-fill" style={{ width: `${Math.min(100, (a().summary.level / maxRoleLevel()) * 100)}%` }} /></div></div>
        </div>
      </section>

      <div class="section-tabs" role="tablist" aria-label={t('acc.contentAria')}>
        <button class={`section-tab ${section() === 'characters' ? 'is-active' : ''}`} role="tab" aria-selected={section() === 'characters'} onClick={() => setSection('characters')}>{t('acc.characters')} <span>{a().characters.length}</span></button>
        <button class={`section-tab ${section() === 'items' ? 'is-active' : ''}`} role="tab" aria-selected={section() === 'items'} onClick={() => setSection('items')}>{t('acc.items')} <span>{a().items.length}</span></button>
        <button class={`section-tab ${section() === 'quests' ? 'is-active' : ''}`} role="tab" aria-selected={section() === 'quests'} onClick={() => setSection('quests')}>{t('acc.quests')} <span>{a().quests.length}</span></button>
      </div>

      <Show when={section() === 'characters' && openedCharacter()?.id} keyed>{(id) => {
        const c = createMemo<Character>((last) => a().characters.find((x) => x.id === id) ?? last!);
        return <CharacterSheet c={c()} fork={forkOf(id)} weapons={a().forks} guide={guideOf(props.catalog, id)} nameOf={(who) => displayName(a().characters.find((x) => x.id === who) ?? { id: who, name: who })} meta={props.meta} busy={busy()} maxLevel={maxCharacterLevel()} maxBreakthrough={limits(id).breakthrough} maxAwaken={limits(id).awaken}
          order={(operation, body) => run(() => props.order(operation, body))} back={() => setOpened(undefined)} move={move} />;
      }}</Show>
      <Show when={section() === 'characters' && !openedCharacter()}>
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
            <span class="result-count">{t('dash.ofTotal', { a: shown(), b: owned() === 'owned' ? a().characters.length : owned() === 'missing' ? missing().length : a().characters.length + missing().length })}</span>
          </div>
          <div class="chip-row char-filters">
            <div class="segmented"><For each={['owned', 'all', 'missing'] as const}>{(o) => (
              <button classList={{ 'is-active': owned() === o }} aria-pressed={owned() === o} onClick={() => setOwned(o)}>{t(`sheet.filter.${o}` as MessageKey)}</button>
            )}</For></div>
            <For each={gear().elements}>{(e) => (
              <button class="element-chip" classList={{ 'is-active': element() === e.id }} aria-pressed={element() === e.id} onClick={() => setElement(element() === e.id ? '' : e.id)}><img src={elementIcon(e.id)} alt="" />{t(`element.${e.id}` as MessageKey)}</button>
            )}</For>
          </div>
          <Show when={shown()} fallback={<div class="inline-empty"><Users size={20} />{t('acc.noChars')}</div>}>
            <div class="char-grid">
              <For each={characterIds()}>{(key) => {
                const c = createMemo<Character>((last) => characterById().get(key) ?? last!); // the card may outlive its character for an instant
                return <CharacterCard c={c()} meta={props.meta} fork={forkOf(c().id)} maxAwaken={limits(c().id).awaken} open={() => setOpened(c().id)} />;
              }}</For>
              <For each={missingRows()}>{(c) => <MissingCard c={c} meta={props.meta} busy={busy()} give={() => void run(() => props.order('characters', { id: c.id }))} />}</For>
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
                <div class="quest-row"><span class="quest-id">{quest.name ? `${quest.name} · ${quest.id}` : quest.id}</span><Show when={quest.tracked}><span class="tracked-badge">{t('acc.tracked')}</span></Show><button class="quiet-button compact" disabled={busy()} onClick={() => void run(() => props.order('finish-quest', { id: quest.id }))}>{t('acc.complete')}</button></div>
              )}</For>
            </div>
          </Show>
        </section>
        <Show when={missions().length}>
          <section class="surface-card content-card">
            <div class="content-heading"><div><h3>{t('mis.title', { n: missionsDone(), total: missions().length })}</h3>
              <p>{t('mis.summary', { played: missions().filter((m) => playable(m) === 'played').length, untested: missions().filter((m) => playable(m) === 'untested').length, doubt: missions().filter((m) => playable(m) === 'doubt').length })}</p></div></div>
            <div class="mission-filters">
              <For each={['story', 'side', 'character', 'moment', 'other', 'doing', 'done']}>{(f) => (
                <button class={`log-tab ${missionFilter() === f ? 'is-active' : ''}`} aria-pressed={missionFilter() === f} onClick={() => setMissionFilter(f)}>{t(`mis.${f}` as MessageKey)} {missions().filter((m) => inFilter(m, f)).length}</button>
              )}</For>
            </div>
            <div class="quest-list mission-list">
              <For each={missions().filter((m) => inFilter(m, missionFilter()))}>{(m) => (
                <div class="quest-row">
                  <span class="mission-name">{m.name}<small>{m.id}</small></span>
                  <span class={`mission-tag is-${playable(m)}`} title={m.doubts.map((d) => t(`mis.why.${d}` as MessageKey)).join(', ')}>{t(`mis.${playable(m)}`)}</span>
                  <span class={`mission-state is-${m.state}`}>{t(`mis.state.${m.state}` as MessageKey)}</span>
                </div>
              )}</For>
            </div>
          </section>
        </Show>
      </Show>
    </div>
  );
}
