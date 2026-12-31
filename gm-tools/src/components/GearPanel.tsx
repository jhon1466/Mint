import { For, Show, createEffect, createMemo, createSignal, on } from 'solid-js';
import { Check, Plus, Search, X } from 'lucide-solid';
import type { Account, Catalog, GearModule } from '../api';
import { displayName, normalizeQuality, qualityLabel, qualityRank, metaQuality, type GameMeta, type Quality } from '../game';
import { useGear } from '../gear';
import { t } from '../i18n';
import { ForkThumb, ModuleThumb, Segmented, StatRow } from './Pieces';

type Props = { account: Account; catalog: Catalog; meta?: GameMeta; order: (operation: string, body?: object) => Promise<boolean> };
const KINDS = ['weapons', 'cores', 'drives'] as const, STATES = ['any', 'free', 'worn'] as const;
type Row = { key: string; id: string; serial: number; name: string; owner?: string | null; level: number; max: number; min: number; quality: Quality; star?: number; module?: GearModule };
const PAGE = 60;

/** Weapons, cartridges and modules of the account: who wears each one, its level and its attributes. */
export default function GearPanel(props: Props) {
  const gear = useGear();
  const [kind, setKind] = createSignal<(typeof KINDS)[number]>('weapons');
  const [state, setState] = createSignal<(typeof STATES)[number]>('any');
  const [query, setQuery] = createSignal('');
  const [limit, setLimit] = createSignal(PAGE);
  const [busy, setBusy] = createSignal(false);
  const [newId, setNewId] = createSignal('');
  const [typed, setTyped] = createSignal<Record<string, string>>({});
  createEffect(on([kind, state, query], () => setLimit(PAGE), { defer: true }));
  createEffect(on(kind, () => setNewId(''), { defer: true }));
  const order = async (operation: string, body: object) => { setBusy(true); try { return await props.order(operation, body); } finally { setBusy(false); } };
  const nameOf = (id: string) => displayName(props.account.characters.find((c) => c.id === id) ?? { id, name: id });
  const people = createMemo(() => [...props.account.characters].sort((a, b) => displayName(a).localeCompare(displayName(b))));
  const moduleName = (id: string) => gear().modules[id]?.name || id;

  const all = createMemo<Row[]>(() => kind() === 'weapons'
    ? props.account.forks.map((f) => ({ key: `f${f.serial}`, id: f.id, serial: f.serial, name: displayName(f), owner: f.owner, level: f.level, min: 1, max: 80, quality: metaQuality(props.meta, 'forks', f.id), star: f.star }))
    : (props.account.modules ?? []).filter((m) => m.core === (kind() === 'cores')).map((m) => ({ key: `m${m.serial}`, id: m.id, serial: m.serial, name: moduleName(m.id), owner: m.owner, level: m.level, min: 0, max: m.maxLevel, quality: normalizeQuality(gear().modules[m.id]?.quality), module: m })));
  const rows = createMemo(() => all()
    .filter((r) => state() === 'any' || (state() === 'worn') === !!r.owner)
    .filter((r) => `${r.name} ${r.owner ? nameOf(r.owner) : ''}`.toLowerCase().includes(query().trim().toLowerCase()))
    .sort((a, b) => qualityRank(b.quality) - qualityRank(a.quality) || b.level - a.level || a.name.localeCompare(b.name) || a.serial - b.serial));
  const byKey = createMemo(() => new Map(rows().map((r) => [r.key, r])));
  const keys = createMemo(() => rows().slice(0, limit()).map((r) => r.key));
  const offers = createMemo(() => (kind() === 'weapons' ? props.catalog.forks.map((f) => ({ id: f.id, name: displayName(f), quality: metaQuality(props.meta, 'forks', f.id) }))
    : (props.catalog.modules ?? []).filter((m) => m.core === (kind() === 'cores') && gear().modules[m.id]?.name).map((m) => ({ id: m.id, name: moduleName(m.id), quality: normalizeQuality(gear().modules[m.id]?.quality) })))
    .sort((a, b) => qualityRank(b.quality) - qualityRank(a.quality) || a.name.localeCompare(b.name)));

  return (
    <section class="surface-card content-card">
      <div class="content-heading"><div><h3>{t('gear.title')}</h3><p>{t('gear.desc')}</p></div>
        <div class="batch-control">
          <select class="input-field gear-new" aria-label={t('gear.new')} value={newId()} onChange={(e) => setNewId(e.currentTarget.value)}><option value="">{t('gear.new')}</option>
            <For each={offers()}>{(o) => <option value={o.id}>{o.name} · {qualityLabel(o.quality)}</option>}</For></select>
          <button class="quiet-button" disabled={busy() || !newId()} onClick={() => void order(kind() === 'weapons' ? 'forks' : 'modules', { id: newId(), amount: 1 })}><Plus size={14} /> {t('sheet.give')}</button>
        </div></div>
      <div class="toolbar">
        <Segmented options={KINDS} value={kind()} change={setKind} label={(k) => t(`gear.${k}`)} />
        <label class="search-box"><Search size={15} /><input placeholder={t('gear.search')} value={query()} onInput={(e) => setQuery(e.currentTarget.value)} /></label>
        <Segmented options={STATES} value={state()} change={setState} label={(s) => t(`gear.${s}`)} />
        <span class="result-count">{t('dash.ofTotal', { a: rows().length, b: all().length })}</span>
      </div>
      <Show when={rows().length} fallback={<div class="inline-empty">{t('gear.none')}</div>}>
        <div class="gear-grid"><For each={keys()}>{(key) => {
          const r = createMemo<Row>((last) => byKey().get(key) ?? last!);
          const text = () => typed()[key] ?? `${r().level}`;
          const ready = () => { const n = Number(text()); return text().trim() !== '' && Number.isInteger(n) && n >= r().min && n <= r().max && n !== r().level; };
          const weapon = () => !r().module;
          return (
            <article class="sheet-card gear-card" data-quality={r().quality}>
              <header><Show when={weapon()} fallback={<ModuleThumb id={r().id} />}><ForkThumb id={r().id} meta={props.meta} /></Show>
                <div><h4>{r().name}</h4><small>{qualityLabel(r().quality)}<Show when={r().star}> · {t('sheet.star', { n: r().star! })}</Show></small></div></header>
              <Show when={r().module}>{(m) => <div class="gear-stats"><For each={m().main}>{(a) => <StatRow id={a.name} value={a.value} />}</For><For each={m().extra}>{(a) => <StatRow id={a.name} value={a.value} soft />}</For></div>}</Show>
              <form class="sheet-field" onSubmit={(e) => { e.preventDefault(); if (ready()) void order(weapon() ? 'fork-level' : 'module-level', { serial: r().serial, level: Number(text()) }).then((ok) => { if (ok) { const { [key]: _, ...rest } = typed(); setTyped(rest); } }); }}>
                <label><span>{t('acc.level')}</span><input class="input-field" type="number" min={r().min} max={r().max} value={text()} onInput={(e) => setTyped({ ...typed(), [key]: e.currentTarget.value })} /></label><small>/ {r().max}</small>
                <button class="quiet-button compact" disabled={busy() || !ready()} aria-label={`${t('sheet.apply')} ${r().name}`}><Check size={14} /></button></form>
              <div class="gear-owner">
                <select class="input-field" aria-label={t('gear.wearer')} disabled={busy()} value={r().owner ?? ''} onChange={(e) => {
                  const id = e.currentTarget.value;
                  e.currentTarget.value = r().owner ?? ''; // until the server says yes
                  if (id && id !== r().owner) void order(weapon() ? 'equip-fork' : 'equip-module', { id, serial: r().serial });
                }}><Show when={!r().owner}><option value="">{t('gear.nobody')}</option></Show><For each={people()}>{(c) => <option value={c.id} selected={c.id === r().owner}>{displayName(c)}</option>}</For></select>
                <Show when={r().owner && !weapon()}><button class="quiet-button compact" disabled={busy()} title={t('gear.remove')} aria-label={`${t('gear.remove')}: ${r().name}`} onClick={() => void order('remove-module', { serial: r().serial })}><X size={14} /></button></Show>
              </div>
            </article>
          );
        }}</For></div>
        <Show when={rows().length > limit()}><div class="load-more"><button class="secondary-button" onClick={() => setLimit((n) => n + PAGE)}>{t('acc.showMore', { n: rows().length - limit() })}</button></div></Show>
      </Show>
    </section>
  );
}
