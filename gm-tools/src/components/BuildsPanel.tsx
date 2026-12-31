import { For, Show, createMemo, createSignal } from 'solid-js';
import { Check, Search, Target, Wand2 } from 'lucide-solid';
import type { Account, Batch, Catalog, Guide } from '../api';
import { displayName, type GameMeta } from '../game';
import { attributeLabel, elementOf, useGear } from '../gear';
import { t, type MessageKey } from '../i18n';
import { planOf, progressOf, toggleGoal } from '../planner';
import BoardView from './BoardView';
import { ElementFilter, ElementTag, Face, ForkThumb, ModuleThumb, Segmented } from './Pieces';

type Props = { account: Account; catalog: Catalog; meta?: GameMeta; order: (operation: string, body?: object) => Promise<boolean>; batch: Batch };
const FILTERS = ['owned', 'pending', 'all'] as const;
const PARTS = ['level', 'abilities', 'fork', 'modules'] as const;

/** The builds that the game itself recommends, how much of each one is worn, and a button to wear it. */
export default function BuildsPanel(props: Props) {
  const gear = useGear();
  const [confirming, setConfirming] = createSignal(false);
  const [query, setQuery] = createSignal('');
  const [element, setElement] = createSignal('');
  const [filter, setFilter] = createSignal<(typeof FILTERS)[number]>('owned');
  const [busy, setBusy] = createSignal(false);
  const [parts, setParts] = createSignal<string[]>([...PARTS]);
  const uid = () => props.account.summary.uid;
  const person = (id: string) => props.catalog.characters.find((c) => c.id === id) ?? { id, name: id };
  const owns = (id: string) => props.account.characters.some((c) => c.id === id);
  const forkName = (id: string) => displayName(props.catalog.forks.find((f) => f.id.toLowerCase() === id.toLowerCase()) ?? { id, name: id });
  const run = async (action: () => Promise<unknown>) => { setBusy(true); try { await action(); } finally { setBusy(false); } };

  const rows = createMemo(() => (props.catalog.guides ?? [])
    .map((g) => ({ guide: g, progress: progressOf(props.account, g) }))
    .filter(({ guide: g, progress }) => {
      const c = props.catalog.characters.find((x) => x.id === g.id);
      if (c?.protagonist && !owns(g.id)) return false; // the account chose the other one
      if (filter() === 'owned' && !progress || filter() === 'pending' && (!progress || progress.done)) return false;
      return (!element() || elementOf(g.id) === element()) && displayName(person(g.id)).toLowerCase().includes(query().trim().toLowerCase());
    })
    .sort((x, y) => displayName(person(x.guide.id)).localeCompare(displayName(person(y.guide.id)))));
  const pending = () => rows().filter((r) => r.progress && !r.progress.done);
  const togglePart = (part: string) => setParts(parts().includes(part) ? parts().filter((p) => p !== part) : [...parts(), part]);
  const body = (g: Guide) => ({ id: g.id, parts: parts() });

  return (
    <section class="surface-card content-card">
      <div class="content-heading">
        <div><h3>{t('build.title')}</h3><p>{t('build.desc')}</p></div>
        <Show when={confirming()} fallback={
          <button class="primary-button" disabled={busy() || !pending().length || !parts().length} onClick={() => setConfirming(true)}><Wand2 size={15} /> {t('build.applyAll', { n: pending().length })}</button>
        }>
          <div class="confirm-inline"><span>{t('build.confirmAll', { n: pending().length })}</span>
            <button class="secondary-button compact" disabled={busy()} onClick={() => void run(async () => { await props.batch(pending().map((r) => ({ operation: 'build', body: body(r.guide) }))); setConfirming(false); })}>{t('build.yes')}</button>
            <button class="quiet-button compact" onClick={() => setConfirming(false)}>{t('acc.cancel')}</button></div>
        </Show>
      </div>
      <div class="toolbar">
        <label class="search-box"><Search size={15} /><input placeholder={t('acc.searchChar')} value={query()} onInput={(e) => setQuery(e.currentTarget.value)} /></label>
        <Segmented options={FILTERS} value={filter()} change={setFilter} label={(f) => t(`build.filter.${f}` as MessageKey)} />
      </div>
      <div class="chip-row char-filters"><ElementFilter value={element()} change={setElement} /></div>
      <div class="chip-row build-parts"><span>{t('build.parts')}</span><For each={PARTS}>{(p) => (
        <label class="check-chip"><input type="checkbox" checked={parts().includes(p)} onChange={() => togglePart(p)} />{t(`build.part.${p}` as MessageKey)}</label>
      )}</For></div>
      <Show when={rows().length} fallback={<div class="inline-empty">{t('acc.noChars')}</div>}>
        <div class="build-grid">
          <For each={rows()}>{({ guide: g, progress }) => (
            <article class="build-card" data-element={elementOf(g.id)}>
              <header>
                <Face c={person(g.id)} meta={props.meta} size={52} />
                <div><h4>{displayName(person(g.id))}</h4><ElementTag id={g.id} /></div>
                <Show when={progress?.done}><span class="done-badge"><Check size={13} /> {t('build.done')}</span></Show>
              </header>
              <div class="build-body">
                <div class="build-gear">
                  <For each={g.forks}>{(id, i) => (
                    <div class="build-line"><ForkThumb id={id} name={forkName(id)} meta={props.meta} /><span><b>{forkName(id)}</b><small>{i() ? t('build.other') : t('build.best')}</small></span></div>
                  )}</For>
                  <div class="build-line"><ModuleThumb id={g.core} /><span><b>{gear().modules[g.core]?.name || g.core}</b><small title={t('build.coreMain')}>{[...new Set(g.coreMain.map(attributeLabel))].join(' / ')}</small></span></div>
                </div>
                <BoardView rows={g.board} size={20} />
              </div>
              <div class="build-attributes"><small>{t('build.attributes')}</small><For each={g.attributes}>{(a, i) => <span><i>{i() + 1}</i>{attributeLabel(a)}</span>}</For></div>
              <Show when={progress} fallback={<p class="sheet-empty">{t('sheet.notOwned')}</p>}>{(p) => (
                <ul class="build-checks">
                  <li classList={{ ok: p().level }}>{t('acc.level')} {g.level}</li>
                  <li classList={{ ok: p().abilities }}>{t('sheet.abilities')}</li>
                  <li classList={{ ok: p().fork }}>{t('sheet.weapon')}</li>
                  <li classList={{ ok: p().core && p().pieces === p().total }}>{t('sheet.modules')} {p().pieces + (p().core ? 1 : 0)}/{p().total + 1}</li>
                </ul>
              )}</Show>
              <footer>
                <Show when={progress} fallback={<Show when={!props.catalog.characters.find((c) => c.id === g.id)?.protagonist}><button class="quiet-button compact" disabled={busy()} onClick={() => void run(() => props.order('characters', { id: g.id }))}>{t('sheet.give')}</button></Show>}>
                  <button class="secondary-button compact" disabled={busy() || progress!.done || !parts().length} title={t('build.apply.help')} onClick={() => void run(() => props.order('build', body(g)))}><Wand2 size={14} /> {t('build.apply')}</button>
                </Show>
                <button class="quiet-button compact" classList={{ 'is-on': planOf(uid()).characters.includes(g.id) }} aria-pressed={planOf(uid()).characters.includes(g.id)} onClick={() => toggleGoal(uid(), g.id)}><Target size={14} /> {planOf(uid()).characters.includes(g.id) ? t('build.inGoals') : t('build.addGoal')}</button>
              </footer>
            </article>
          )}</For>
        </div>
      </Show>
    </section>
  );
}
