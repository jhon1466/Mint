import { For, Show, createEffect, createMemo, createSignal, on } from 'solid-js';
import { ArrowRight, Car, Check, LoaderCircle, Package, Search, Shield, Sparkles, UserPlus, Users, X, Zap } from 'lucide-solid';
import type { Account, Batch, Catalog, Notify } from '../api';
import { CATEGORIES, categoryLabel, displayName, formatNumber, itemCategory, metaIcon, metaQuality, qualityLabel, qualityRank, typeLabel, type CategoryId, type GameMeta, type Quality } from '../game';
import { t } from '../i18n';
import Media from './Media';

type Section = 'items' | 'forks' | 'characters' | 'fashions' | 'vehicles' | 'progress';
type Fashion = Catalog['fashions'][number];

type Props = {
  account: Account;
  catalog: Catalog;
  meta?: GameMeta;
  order: (operation: string, body?: object) => Promise<boolean>;
  batch: Batch;
  notify: Notify;
};

const PAGE = 60;

export default function GiftPanel(props: Props) {
  const [section, setSection] = createSignal<Section>('items');
  const [query, setQuery] = createSignal('');
  const [category, setCategory] = createSignal<CategoryId>('all');
  const [quality, setQuality] = createSignal<Quality | 'all'>('all');
  const [limit, setLimit] = createSignal(PAGE);
  const [selectedItem, setSelectedItem] = createSignal('');
  const [selectedFork, setSelectedFork] = createSignal('');
  const [selectedCharacter, setSelectedCharacter] = createSignal('');
  const [selectedFashion, setSelectedFashion] = createSignal('');
  const [selectedVehicle, setSelectedVehicle] = createSignal('');
  const [amount, setAmount] = createSignal('1');
  const [forkAmount, setForkAmount] = createSignal('1');
  const [roleLevel, setRoleLevel] = createSignal('');
  const [allLevel, setAllLevel] = createSignal('');
  const [busy, setBusy] = createSignal(false);
  const [confirmQuests, setConfirmQuests] = createSignal(false);
  const account = () => props.account;
  const maxRoleLevel = () => props.catalog.maxRoleLevel;
  const maxCharacterLevel = () => props.meta?.maxCharacterLevel ?? 80;
  const needle = () => query().trim().toLowerCase();

  createEffect(on(section, () => {
    setQuery('');
    setCategory('all');
    setQuality('all');
    setLimit(PAGE);
    setConfirmQuests(false);
  }));
  createEffect(on([query, category, quality], () => setLimit(PAGE), { defer: true }));

  const run = async (action: () => Promise<unknown>) => {
    setBusy(true);
    try { return await action(); } finally { setBusy(false); }
  };

  const itemRows = createMemo(() => {
    const filter = needle();
    return props.catalog.items
      .filter((item) => !filter || `${displayName(item)} ${item.id} ${item.type}`.toLowerCase().includes(filter))
      .filter((item) => category() === 'all' || itemCategory(item.type) === category())
      .filter((item) => quality() === 'all' || metaQuality(props.meta, 'items', item.id) === quality())
      .sort((x, y) => qualityRank(metaQuality(props.meta, 'items', y.id)) - qualityRank(metaQuality(props.meta, 'items', x.id)) || displayName(x).localeCompare(displayName(y)));
  });
  const forkRows = createMemo(() => {
    const filter = needle();
    return props.catalog.forks
      .filter((fork) => !filter || `${displayName(fork)} ${fork.id}`.toLowerCase().includes(filter))
      .filter((fork) => quality() === 'all' || metaQuality(props.meta, 'forks', fork.id) === quality())
      .sort((x, y) => qualityRank(metaQuality(props.meta, 'forks', y.id)) - qualityRank(metaQuality(props.meta, 'forks', x.id)) || displayName(x).localeCompare(displayName(y)));
  });
  const missingCharacters = createMemo(() => {
    const owned = new Set(account().characters.map((c) => c.id));
    return props.catalog.characters
      .filter((c) => !c.protagonist && !owned.has(c.id))
      .sort((x, y) => qualityRank(metaQuality(props.meta, 'characters', y.id)) - qualityRank(metaQuality(props.meta, 'characters', x.id)) || displayName(x).localeCompare(displayName(y)));
  });
  const fashionCharacter = (f: Fashion) => props.catalog.characters.find((c) => c.id === f.characterId);
  const fashionCharacterName = (f: Fashion) => fashionCharacter(f)?.name ?? f.characterId;
  const fashionIcon = (f: Fashion) => metaIcon(props.meta, 'items', f.id) ?? metaIcon(props.meta, 'characters', f.characterId);
  const missingFashions = createMemo(() => {
    const owned = new Set(account().fashions.map((f) => f.id));
    return props.catalog.fashions
      .filter((f) => !owned.has(f.id))
      .sort((x, y) => Number(x.characterId) - Number(y.characterId) || displayName(x).localeCompare(displayName(y)));
  });
  const importantRows = createMemo(() => {
    const filter = needle();
    return missingCharacters().filter((c) => !filter || `${displayName(c)} ${c.id}`.toLowerCase().includes(filter));
  });
  const fashionRows = createMemo(() => {
    const filter = needle();
    return missingFashions().filter((f) => !filter || `${displayName(f)} ${f.id} ${fashionCharacterName(f)}`.toLowerCase().includes(filter));
  });
  const missingVehicles = createMemo(() => {
    const owned = new Set(account().vehicles.map((v) => v.id));
    return props.catalog.vehicles
      .filter((v) => !owned.has(v.id))
      .sort((x, y) => displayName(x).localeCompare(displayName(y)) || x.vehicleId.localeCompare(y.vehicleId));
  });
  const vehicleRows = createMemo(() => {
    const filter = needle();
    return missingVehicles().filter((v) => !filter || `${displayName(v)} ${v.id} ${v.vehicleId}`.toLowerCase().includes(filter));
  });

  const activeItem = () => props.catalog.items.find((item) => item.id === selectedItem()) ?? itemRows()[0];
  const activeFork = () => props.catalog.forks.find((fork) => fork.id === selectedFork()) ?? forkRows()[0];
  const activeCharacter = () => missingCharacters().find((c) => c.id === selectedCharacter()) ?? missingCharacters()[0];
  const activeFashion = () => missingFashions().find((f) => f.id === selectedFashion()) ?? missingFashions()[0];
  const activeVehicle = () => missingVehicles().find((v) => v.id === selectedVehicle()) ?? missingVehicles()[0];
  const ownedItem = (id: string) => account().items.find((item) => item.id === id)?.amount ?? 0;
  const ownedFork = (id: string) => account().forks.filter((fork) => fork.id === id).length;
  const canQuests = () => account().quests.length > 0;
  const canTeleports = () => account().teleports < props.catalog.teleports;
  const canMaxLevel = () => account().summary.level < maxRoleLevel();
  const canAllCharacters = () => missingCharacters().length > 0;
  const canAllFashions = () => missingFashions().length > 0;
  const canAllVehicles = () => missingVehicles().length > 0;
  const canAllLevels = () => !!allLevel() && account().characters.some((c) => c.level !== Number(allLevel()));

  const pickItem = (id: string) => { setSelectedItem(id); setAmount('1'); };
  const pickFork = (id: string) => { setSelectedFork(id); setForkAmount('1'); };
  const pickCharacter = (id: string) => setSelectedCharacter(id);
  const pickFashion = (id: string) => setSelectedFashion(id);
  const pickVehicle = (id: string) => setSelectedVehicle(id);
  const giveItem = (e: Event) => { e.preventDefault(); const current = activeItem(); if (current) void run(() => props.order('items', { id: current.id, amount: Number(amount()) })); };
  const giveFork = (e: Event) => { e.preventDefault(); const current = activeFork(); if (current) void run(() => props.order('forks', { id: current.id, amount: Number(forkAmount()) })); };
  const giveCharacter = () => { const current = activeCharacter(); if (current) void run(() => props.order('characters', { id: current.id })); };
  const giveAllCharacters = () => void run(() => props.order('all-characters'));
  const giveFashion = () => { const current = activeFashion(); if (current) void run(() => props.order('fashions', { id: current.id })); };
  const giveAllFashions = () => void run(() => props.order('all-fashions'));
  const giveVehicle = () => { const current = activeVehicle(); if (current) void run(() => props.order('vehicles', { id: current.id })); };
  const giveAllVehicles = () => void run(() => props.order('all-vehicles'));
  const unlockTeleports = () => void run(() => props.order('teleports'));
  const raiseToMax = () => void run(() => props.order('role-level', { level: maxRoleLevel() }));
  const raiseAccount = (e: Event) => {
    e.preventDefault();
    if (Number(roleLevel()) <= account().summary.level) return;
    void run(() => props.order('role-level', { level: Number(roleLevel()) }).then((ok) => { if (ok) setRoleLevel(''); }));
  };
  const finishAllQuests = () => void run(async () => {
    const operations = account().quests.map((quest) => ({ operation: 'finish-quest', body: { id: quest.id } }));
    await props.batch(operations);
    setConfirmQuests(false);
  });
  const applyAllLevels = () => void run(async () => {
    const target = Number(allLevel());
    if (!Number.isInteger(target) || target < 1 || target > maxCharacterLevel()) {
      props.notify(t('acc.invalidLevel', { max: maxCharacterLevel() }), true);
      return;
    }
    const operations = account().characters.filter((c) => c.level !== target).map((c) => ({ operation: 'character-level', body: { id: c.id, level: target } }));
    if (!operations.length) {
      props.notify(t('acc.alreadyLevel', { n: target }));
      return;
    }
    const ok = await props.batch(operations);
    if (ok) setAllLevel('');
  });
  const qualityOptions: (Quality | 'all')[] = ['all', 'red', 'orange', 'purple', 'blue', 'green', 'white'];

  return (
    <div class="page gifts-page">
      <div class="section-tabs" role="tablist" aria-label={t('gift.aria')}>
        <button class={`section-tab ${section() === 'items' ? 'is-active' : ''}`} role="tab" aria-selected={section() === 'items'} onClick={() => setSection('items')}>{t('acc.items')} <span>{props.catalog.items.length}</span></button>
        <button class={`section-tab ${section() === 'forks' ? 'is-active' : ''}`} role="tab" aria-selected={section() === 'forks'} onClick={() => setSection('forks')}>{t('acc.forks')} <span>{props.catalog.forks.length}</span></button>
        <button class={`section-tab ${section() === 'characters' ? 'is-active' : ''}`} role="tab" aria-selected={section() === 'characters'} onClick={() => setSection('characters')}>{t('acc.characters')} <span>{missingCharacters().length}</span></button>
        <button class={`section-tab ${section() === 'fashions' ? 'is-active' : ''}`} role="tab" aria-selected={section() === 'fashions'} onClick={() => setSection('fashions')}>{t('acc.fashions')} <span>{missingFashions().length}</span></button>
        <button class={`section-tab ${section() === 'vehicles' ? 'is-active' : ''}`} role="tab" aria-selected={section() === 'vehicles'} onClick={() => setSection('vehicles')}>{t('acc.vehicles')} <span>{missingVehicles().length}</span></button>
        <button class={`section-tab ${section() === 'progress' ? 'is-active' : ''}`} role="tab" aria-selected={section() === 'progress'} onClick={() => setSection('progress')}>{t('gift.progress')}</button>
      </div>

      <Show when={section() === 'items'}>
        <div class="catalog-layout">
          <section class="surface-card catalog-panel">
            <div class="content-heading">
              <div><h3>{t('gift.itemsTitle')}</h3><p>{t('gift.itemsDesc')}</p></div>
              <span class="result-count">{t('dash.ofTotal', { a: itemRows().length, b: props.catalog.items.length })}</span>
            </div>
            <div class="toolbar">
              <label class="search-box"><Search size={15} /><input placeholder={t('gift.searchItem')} value={query()} onInput={(e) => setQuery(e.currentTarget.value)} /><Show when={query()}><button type="button" onClick={() => setQuery('')} aria-label={t('acc.clearSearch')}><X size={14} /></button></Show></label>
              <label class="select-label">{t('acc.quality')}<select class="input-field compact" value={quality()} onChange={(e) => setQuality(e.currentTarget.value as Quality | 'all')}>
                <For each={qualityOptions}>{(q) => <option value={q}>{q === 'all' ? t('acc.allQualities') : qualityLabel(q)}</option>}</For>
              </select></label>
            </div>
            <div class="chip-row">
              <For each={CATEGORIES}>{(entry) => <button class={`filter-chip ${category() === entry.id ? 'is-active' : ''}`} onClick={() => setCategory(entry.id)}>{categoryLabel(entry.id)}</button>}</For>
            </div>
            <Show when={itemRows().length} fallback={<div class="inline-empty"><Package size={20} />{t('gift.noMatch')}</div>}>
              <div class="catalog-grid">
                <For each={itemRows().slice(0, limit())}>{(item) => (
                  <button class={`item-card ${activeItem()?.id === item.id ? 'is-selected' : ''}`} data-quality={metaQuality(props.meta, 'items', item.id)} aria-pressed={activeItem()?.id === item.id} onClick={() => pickItem(item.id)}>
                    <div class="item-thumb"><Media src={metaIcon(props.meta, 'items', item.id)} alt={displayName(item)} fallback={displayName(item).slice(0, 1)} /></div>
                    <span class="item-name">{displayName(item)}</span>
                    <small class="item-id">{item.id}</small>
                    <Show when={ownedItem(item.id) > 0}><span class="item-owned">×{formatNumber(ownedItem(item.id))}</span></Show>
                  </button>
                )}</For>
              </div>
              <Show when={itemRows().length > limit()}><div class="load-more"><button class="secondary-button" onClick={() => setLimit((n) => n + PAGE)}>{t('acc.showMore', { n: itemRows().length - limit() })}</button></div></Show>
            </Show>
          </section>
          <aside class="preview-column">
            <Show when={activeItem()} fallback={<div class="surface-card preview-card preview-empty"><Package size={26} /><p>{t('gift.pickItem')}</p></div>}>
              {(item) => (
                <div class="surface-card preview-card" data-quality={metaQuality(props.meta, 'items', item().id)}>
                  <div class="preview-art"><Media src={metaIcon(props.meta, 'items', item().id)} alt={displayName(item())} fallback={displayName(item()).slice(0, 1)} /></div>
                  <div class="eyebrow">{t('gift.selectedItem')}</div>
                  <h3 class="preview-name">{displayName(item())}</h3>
                  <p class="preview-id">{item().id}</p>
                  <div class="preview-chips"><span class="quality-chip" data-quality={metaQuality(props.meta, 'items', item().id)}>{qualityLabel(metaQuality(props.meta, 'items', item().id))}</span><span class="muted-chip">{typeLabel(item().type)}</span></div>
                  <div class="preview-owned"><Package size={14} /><span>{t('gift.inBag')}</span><b>{formatNumber(ownedItem(item().id))}</b></div>
                  <form class="amount-form" onSubmit={giveItem}>
                    <label class="inline-label">{t('gift.amount')}<input class="input-field" type="number" min="1" max={item().max || undefined} value={amount()} onInput={(e) => setAmount(e.currentTarget.value)} /></label>
                    <button class="primary-button" disabled={busy() || !(Number(amount()) > 0)}>{busy() ? <LoaderCircle size={15} class="spin" /> : <ArrowRight size={15} />} {t('gift.giveItem')}</button>
                  </form>
                  <div class="quick-amounts"><button type="button" onClick={() => setAmount('1')}>1</button><button type="button" onClick={() => setAmount('10')}>10</button><button type="button" onClick={() => setAmount('100')}>100</button></div>
                  <p class="preview-note">{t('gift.maxStack', { max: item().max || t('gift.noLimit') })}</p>
                </div>
              )}
            </Show>
          </aside>
        </div>
      </Show>

      <Show when={section() === 'forks'}>
        <div class="catalog-layout">
          <section class="surface-card catalog-panel">
            <div class="content-heading"><div><h3>{t('gift.forksTitle')}</h3><p>{t('gift.forksDesc')}</p></div><span class="result-count">{t('dash.ofTotal', { a: forkRows().length, b: props.catalog.forks.length })}</span></div>
            <div class="toolbar">
              <label class="search-box"><Search size={15} /><input placeholder={t('acc.searchFork')} value={query()} onInput={(e) => setQuery(e.currentTarget.value)} /><Show when={query()}><button type="button" onClick={() => setQuery('')} aria-label={t('acc.clearSearch')}><X size={14} /></button></Show></label>
              <label class="select-label">{t('acc.quality')}<select class="input-field compact" value={quality()} onChange={(e) => setQuality(e.currentTarget.value as Quality | 'all')}><For each={qualityOptions}>{(q) => <option value={q}>{q === 'all' ? t('acc.allQualities') : qualityLabel(q)}</option>}</For></select></label>
            </div>
            <Show when={forkRows().length} fallback={<div class="inline-empty"><Shield size={20} />{t('acc.noForks')}</div>}>
              <div class="catalog-grid catalog-grid-wide">
                <For each={forkRows().slice(0, limit())}>{(fork) => (
                  <button class={`item-card ${activeFork()?.id === fork.id ? 'is-selected' : ''}`} data-quality={metaQuality(props.meta, 'forks', fork.id)} aria-pressed={activeFork()?.id === fork.id} onClick={() => pickFork(fork.id)}>
                    <div class="item-thumb"><Media src={metaIcon(props.meta, 'forks', fork.id)} alt={displayName(fork)} fallback={displayName(fork).slice(0, 1)} /></div>
                    <span class="item-name">{displayName(fork)}</span><small class="item-id">{fork.id}</small>
                    <Show when={ownedFork(fork.id) > 0}><span class="item-owned">×{ownedFork(fork.id)}</span></Show>
                  </button>
                )}</For>
              </div>
              <Show when={forkRows().length > limit()}><div class="load-more"><button class="secondary-button" onClick={() => setLimit((n) => n + PAGE)}>{t('acc.showMore', { n: forkRows().length - limit() })}</button></div></Show>
            </Show>
          </section>
          <aside class="preview-column">
            <Show when={activeFork()} fallback={<div class="surface-card preview-card preview-empty"><Shield size={26} /><p>{t('gift.pickFork')}</p></div>}>
              {(fork) => (
                <div class="surface-card preview-card" data-quality={metaQuality(props.meta, 'forks', fork().id)}>
                  <div class="preview-art"><Media src={metaIcon(props.meta, 'forks', fork().id)} alt={displayName(fork())} fallback={displayName(fork()).slice(0, 1)} /></div>
                  <div class="eyebrow">{t('gift.selectedFork')}</div><h3 class="preview-name">{displayName(fork())}</h3><p class="preview-id">{fork().id}</p>
                  <div class="preview-chips"><span class="quality-chip" data-quality={metaQuality(props.meta, 'forks', fork().id)}>{qualityLabel(metaQuality(props.meta, 'forks', fork().id))}</span></div>
                  <div class="preview-owned"><Shield size={14} /><span>{t('gift.inArmory')}</span><b>{ownedFork(fork().id)}</b></div>
                  <form class="amount-form" onSubmit={giveFork}><label class="inline-label">{t('gift.amountRange')}<input class="input-field" type="number" min="1" max="20" value={forkAmount()} onInput={(e) => setForkAmount(e.currentTarget.value)} /></label><button class="primary-button" disabled={busy() || !(Number(forkAmount()) > 0)}>{busy() ? <LoaderCircle size={15} class="spin" /> : <ArrowRight size={15} />} {t('gift.giveFork')}</button></form>
                  <p class="preview-note">{t('gift.forkNote')}</p>
                </div>
              )}
            </Show>
          </aside>
        </div>
      </Show>

      <Show when={section() === 'characters'}>
        <div class="catalog-layout">
          <section class="surface-card catalog-panel">
            <div class="content-heading"><div><h3>{t('gift.charsTitle')}</h3><p>{t('gift.charsDesc')}</p></div><button class="quiet-button" disabled={busy() || !canAllCharacters()} onClick={giveAllCharacters}><Users size={14} /> {t('gift.giveAll', { n: missingCharacters().length })}</button></div>
            <div class="toolbar">
              <label class="search-box"><Search size={15} /><input placeholder={t('acc.searchChar')} value={query()} onInput={(e) => setQuery(e.currentTarget.value)} /><Show when={query()}><button type="button" onClick={() => setQuery('')} aria-label={t('acc.clearSearch')}><X size={14} /></button></Show></label>
              <span class="result-count">{t('dash.ofTotal', { a: importantRows().length, b: missingCharacters().length })}</span>
            </div>
            <Show when={importantRows().length} fallback={<div class="inline-empty"><Check size={20} />{missingCharacters().length ? t('gift.noMatchShort') : t('gift.allCharsOwned')}</div>}>
              <div class="character-grid">
                <For each={importantRows()}>{(c) => (
                  <button class={`character-card selectable ${activeCharacter()?.id === c.id ? 'is-selected' : ''}`} data-quality={metaQuality(props.meta, 'characters', c.id)} aria-pressed={activeCharacter()?.id === c.id} onClick={() => pickCharacter(c.id)}>
                    <div class="character-art"><Media src={metaIcon(props.meta, 'characters', c.id)} alt={displayName(c)} fallback={displayName(c).slice(0, 1)} /></div>
                    <div class="character-info"><div class="character-name">{displayName(c)}</div><div class="character-id">{c.id}</div><div class="character-tags"><span>{qualityLabel(metaQuality(props.meta, 'characters', c.id))}</span></div></div>
                  </button>
                )}</For>
              </div>
            </Show>
          </section>
          <aside class="preview-column">
            <Show when={activeCharacter()} fallback={<div class="surface-card preview-card preview-empty"><Check size={26} /><p>{t('gift.noCharsLeft')}</p></div>}>
              {(character) => (
                <div class="surface-card preview-card" data-quality={metaQuality(props.meta, 'characters', character().id)}>
                  <div class="preview-art"><Media src={metaIcon(props.meta, 'characters', character().id)} alt={displayName(character())} fallback={displayName(character()).slice(0, 1)} /></div>
                  <div class="eyebrow">{t('gift.selectedChar')}</div><h3 class="preview-name">{displayName(character())}</h3><p class="preview-id">{character().id}</p>
                  <div class="preview-chips"><span class="quality-chip" data-quality={metaQuality(props.meta, 'characters', character().id)}>{qualityLabel(metaQuality(props.meta, 'characters', character().id))}</span></div>
                  <div class="preview-owned"><UserPlus size={14} /><span>{t('gift.pendingAdd')}</span></div>
                  <button class="primary-button full-button" disabled={busy()} onClick={giveCharacter}>{busy() ? <LoaderCircle size={15} class="spin" /> : <UserPlus size={15} />} {t('gift.giveChar')}</button>
                  <p class="preview-note">{t('gift.charNote')}</p>
                </div>
              )}
            </Show>
          </aside>
        </div>
      </Show>

      <Show when={section() === 'fashions'}>
        <div class="catalog-layout">
          <section class="surface-card catalog-panel">
            <div class="content-heading">
              <div><h3>{t('gift.fashionsTitle')}</h3><p>{t('gift.fashionsDesc')}</p></div>
              <button class="quiet-button" disabled={busy() || !canAllFashions()} onClick={giveAllFashions}><Sparkles size={14} /> {t('gift.giveAll', { n: missingFashions().length })}</button>
            </div>
            <div class="toolbar">
              <label class="search-box"><Search size={15} /><input placeholder={t('gift.searchFashion')} value={query()} onInput={(e) => setQuery(e.currentTarget.value)} /><Show when={query()}><button type="button" onClick={() => setQuery('')} aria-label={t('acc.clearSearch')}><X size={14} /></button></Show></label>
              <span class="result-count">{t('dash.ofTotal', { a: fashionRows().length, b: missingFashions().length })}</span>
            </div>
            <Show when={fashionRows().length} fallback={<div class="inline-empty"><Check size={20} />{missingFashions().length ? t('gift.noMatchShort') : t('gift.allFashionsOwned')}</div>}>
              <div class="character-grid">
                <For each={fashionRows()}>{(f) => (
                  <button class={`character-card selectable ${activeFashion()?.id === f.id ? 'is-selected' : ''}`} data-quality={metaQuality(props.meta, 'items', f.id)} aria-pressed={activeFashion()?.id === f.id} onClick={() => pickFashion(f.id)}>
                    <div class="character-art"><Media src={fashionIcon(f)} alt={displayName(f)} fallback={fashionCharacterName(f).slice(0, 1)} /></div>
                    <div class="character-info">
                      <div class="character-name">{displayName(f)}</div>
                      <div class="character-id">{fashionCharacterName(f)} · {f.id}</div>
                      <div class="character-tags"><span>{t('gift.fashionTag')}</span><span>{qualityLabel(metaQuality(props.meta, 'items', f.id))}</span></div>
                    </div>
                  </button>
                )}</For>
              </div>
            </Show>
          </section>
          <aside class="preview-column">
            <Show when={activeFashion()} fallback={<div class="surface-card preview-card preview-empty"><Check size={26} /><p>{t('gift.noFashionsLeft')}</p></div>}>
              {(fashion) => (
                <div class="surface-card preview-card" data-quality={metaQuality(props.meta, 'items', fashion().id)}>
                  <div class="preview-art"><Media src={fashionIcon(fashion())} alt={displayName(fashion())} fallback={fashionCharacterName(fashion()).slice(0, 1)} /></div>
                  <div class="eyebrow">{t('gift.selectedFashion')}</div>
                  <h3 class="preview-name">{displayName(fashion())}</h3>
                  <p class="preview-id">{fashionCharacterName(fashion())} · {fashion().id}</p>
                  <div class="preview-chips"><span class="quality-chip" data-quality={metaQuality(props.meta, 'items', fashion().id)}>{qualityLabel(metaQuality(props.meta, 'items', fashion().id))}</span><span class="muted-chip">{fashionCharacterName(fashion())}</span></div>
                  <div class="preview-owned"><Sparkles size={14} /><span>{t('gift.pendingUnlock')}</span></div>
                  <button class="primary-button full-button" disabled={busy()} onClick={giveFashion}>{busy() ? <LoaderCircle size={15} class="spin" /> : <Sparkles size={15} />} {t('gift.giveFashion')}</button>
                  <p class="preview-note">{t('gift.fashionNote')}</p>
                </div>
              )}
            </Show>
          </aside>
        </div>
      </Show>

      <Show when={section() === 'vehicles'}>
        <div class="catalog-layout">
          <section class="surface-card catalog-panel">
            <div class="content-heading">
              <div><h3>{t('gift.vehiclesTitle')}</h3><p>{t('gift.vehiclesDesc')}</p></div>
              <button class="quiet-button" disabled={busy() || !canAllVehicles()} onClick={giveAllVehicles}><Car size={14} /> {t('gift.giveAll', { n: missingVehicles().length })}</button>
            </div>
            <div class="toolbar">
              <label class="search-box"><Search size={15} /><input placeholder={t('gift.searchVehicle')} value={query()} onInput={(e) => setQuery(e.currentTarget.value)} /><Show when={query()}><button type="button" onClick={() => setQuery('')} aria-label={t('acc.clearSearch')}><X size={14} /></button></Show></label>
              <span class="result-count">{t('dash.ofTotal', { a: vehicleRows().length, b: missingVehicles().length })}</span>
            </div>
            <Show when={vehicleRows().length} fallback={<div class="inline-empty"><Check size={20} />{missingVehicles().length ? t('gift.noMatchShort') : t('gift.allVehiclesOwned')}</div>}>
              <div class="character-grid">
                <For each={vehicleRows()}>{(v) => (
                  <button class={`character-card selectable ${activeVehicle()?.id === v.id ? 'is-selected' : ''}`} data-quality={metaQuality(props.meta, 'items', v.id)} aria-pressed={activeVehicle()?.id === v.id} onClick={() => pickVehicle(v.id)}>
                    <div class="character-art"><Media src={metaIcon(props.meta, 'items', v.id)} alt={displayName(v)} fallback={displayName(v).slice(0, 1)} /></div>
                    <div class="character-info">
                      <div class="character-name">{displayName(v)}</div>
                      <div class="character-id">{v.vehicleId} · {v.id}</div>
                      <div class="character-tags"><span>{t('gift.vehicleTag')}</span><span>{qualityLabel(metaQuality(props.meta, 'items', v.id))}</span></div>
                    </div>
                  </button>
                )}</For>
              </div>
            </Show>
          </section>
          <aside class="preview-column">
            <Show when={activeVehicle()} fallback={<div class="surface-card preview-card preview-empty"><Check size={26} /><p>{t('gift.noVehiclesLeft')}</p></div>}>
              {(v) => (
                <div class="surface-card preview-card" data-quality={metaQuality(props.meta, 'items', v().id)}>
                  <div class="preview-art"><Media src={metaIcon(props.meta, 'items', v().id)} alt={displayName(v())} fallback={displayName(v()).slice(0, 1)} /></div>
                  <div class="eyebrow">{t('gift.selectedVehicle')}</div>
                  <h3 class="preview-name">{displayName(v())}</h3>
                  <p class="preview-id">{v().vehicleId} · {v().id}</p>
                  <div class="preview-chips"><span class="quality-chip" data-quality={metaQuality(props.meta, 'items', v().id)}>{qualityLabel(metaQuality(props.meta, 'items', v().id))}</span><span class="muted-chip">{t('gift.vehicleTag')}</span></div>
                  <div class="preview-owned"><Car size={14} /><span>{t('gift.pendingAdd')}</span></div>
                  <button class="primary-button full-button" disabled={busy()} onClick={giveVehicle}>{busy() ? <LoaderCircle size={15} class="spin" /> : <Car size={15} />} {t('gift.giveVehicle')}</button>
                  <p class="preview-note">{t('gift.vehicleNote')}</p>
                </div>
              )}
            </Show>
          </aside>
        </div>
      </Show>

      <Show when={section() === 'progress'}>
        <div class="progress-grid">
          <form class="surface-card progress-card" onSubmit={raiseAccount}>
            <div class="panel-heading"><div><div class="eyebrow">{t('gift.accountEyebrow')}</div><h3 class="panel-title">{t('gift.accountLevelTitle')}</h3></div><div class="panel-icon"><Sparkles size={17} /></div></div>
            <div class="level-line"><b>{account().summary.level}</b><span>/ {maxRoleLevel()}</span><div class="progress-track"><div class="progress-fill" style={{ width: `${Math.min(100, (account().summary.level / maxRoleLevel()) * 100)}%` }} /></div></div>
            <p class="card-caption">{t('gift.accountLevelDesc')}</p>
            <div class="form-line"><label class="inline-label">{t('gift.raiseTo')}<input class="input-field compact" type="number" min={account().summary.level + 1} max={maxRoleLevel()} value={roleLevel()} onInput={(e) => setRoleLevel(e.currentTarget.value)} /></label><button class="primary-button" disabled={busy() || !(Number(roleLevel()) > account().summary.level)}><ArrowRight size={15} /> {t('gift.raise')}</button></div>
            <button type="button" class="quiet-button" disabled={busy() || !canMaxLevel()} onClick={raiseToMax}><Sparkles size={14} /> {t('gift.toMax', { max: maxRoleLevel() })}</button>
          </form>

          <section class="surface-card progress-card">
            <div class="panel-heading"><div><div class="eyebrow">{t('gift.mapEyebrow')}</div><h3 class="panel-title">{t('acc.teleports')}</h3></div><div class="panel-icon"><Zap size={17} /></div></div>
            <div class="level-line"><b>{account().teleports}</b><span>/ {props.catalog.teleports}</span><div class="progress-track"><div class="progress-fill" style={{ width: `${Math.min(100, (account().teleports / props.catalog.teleports) * 100)}%` }} /></div></div>
            <p class="card-caption">{t('gift.teleportsDesc')}</p>
            <button class="primary-button" disabled={busy() || !canTeleports()} onClick={unlockTeleports}><Zap size={15} /> {t('gift.openAll')}</button>
          </section>

          <section class="surface-card progress-card">
            <div class="panel-heading"><div><div class="eyebrow">{t('gift.teamEyebrow')}</div><h3 class="panel-title">{t('dash.quickActions')}</h3></div><div class="panel-icon"><Users size={17} /></div></div>
            <div class="quick-grid">
              <button class="quick-action" disabled={busy() || !canAllCharacters()} onClick={giveAllCharacters}><span class="quick-action-icon"><Users size={17} /></span><span><b>{t('dash.giveAllChars')}</b><small>{missingCharacters().length ? t('gift.toAdd', { n: missingCharacters().length }) : t('dash.nothingPending')}</small></span></button>
              <button class="quick-action" disabled={busy() || !canAllFashions()} onClick={giveAllFashions}><span class="quick-action-icon"><Sparkles size={17} /></span><span><b>{t('gift.giveAllFashions')}</b><small>{missingFashions().length ? t('gift.toUnlock', { n: missingFashions().length }) : t('dash.nothingPending')}</small></span></button>
              <button class="quick-action" disabled={busy() || !canAllVehicles()} onClick={giveAllVehicles}><span class="quick-action-icon"><Car size={17} /></span><span><b>{t('gift.giveAllVehicles')}</b><small>{missingVehicles().length ? t('gift.toAdd', { n: missingVehicles().length }) : t('dash.nothingPending')}</small></span></button>
              <Show when={confirmQuests()} fallback={<button class="quick-action" disabled={busy() || !canQuests()} onClick={() => setConfirmQuests(true)}><span class="quick-action-icon"><Check size={17} /></span><span><b>{t('gift.completeAllQuests')}</b><small>{account().quests.length ? t('dash.inProgress', { n: account().quests.length }) : t('gift.nothingInProgress')}</small></span></button>}>
                <div class="quick-action confirm-quick"><span class="quick-action-icon"><Check size={17} /></span><span><b>{t('gift.completeQuestsQ', { n: account().quests.length })}</b><small>{t('gift.completeQuestsHint')}</small></span><button class="quiet-button compact" disabled={busy()} onClick={finishAllQuests}>{t('gift.yes')}</button><button class="quiet-button compact" onClick={() => setConfirmQuests(false)}>{t('gift.no')}</button></div>
              </Show>
              <div class="quick-action quick-action-form">
                <span class="quick-action-icon"><Sparkles size={17} /></span>
                <span class="quick-action-form-main"><b>{t('gift.levelForAllChars')}</b><label class="inline-label"><input class="input-field compact" type="number" min="1" max={maxCharacterLevel()} placeholder={`1–${maxCharacterLevel()}`} value={allLevel()} onInput={(e) => setAllLevel(e.currentTarget.value)} /><button class="quiet-button compact" disabled={busy() || !canAllLevels()} onClick={applyAllLevels}>{t('gift.apply')}</button></label></span>
              </div>
            </div>
            <Show when={!canAllCharacters() && !canAllFashions() && !canAllVehicles() && !canQuests() && account().characters.length > 0}><div class="inline-hint"><Check size={14} /><span>{t('gift.allUpToDate')}</span></div></Show>
          </section>

          <section class="surface-card progress-card progress-account">
            <div class="panel-heading"><div><div class="eyebrow">{t('gift.summaryEyebrow')}</div><h3 class="panel-title">{account().summary.name || t('account.active')}</h3></div><div class="panel-icon"><Package size={17} /></div></div>
            <div class="progress-account-grid"><div><span>{t('acc.characters')}</span><b>{account().characters.length}</b></div><div><span>{t('acc.vehicles')}</span><b>{account().vehicles.length}</b></div><div><span>{t('acc.fashions')}</span><b>{account().fashions.length}</b></div><div><span>{t('acc.items')}</span><b>{account().items.length}</b></div><div><span>{t('acc.forks')}</span><b>{account().forks.length}</b></div><div><span>{t('acc.quests')}</span><b>{account().quests.length}</b></div><div><span>{t('gift.completed')}</span><b>{account().completedQuests}</b></div><div><span>{t('acc.teleports')}</span><b>{account().teleports}</b></div></div>
          </section>
        </div>
      </Show>
    </div>
  );
}
