import { For, Show, createMemo, createSignal } from 'solid-js';
import { Gift, Heart, Plus } from 'lucide-solid';
import type { Account, Catalog, GiftItem } from '../api';
import { displayName, formatNumber, metaIcon, metaQuality, type GameMeta } from '../game';
import { elementOf } from '../gear';
import { t } from '../i18n';
import Media from './Media';
import { Face, Segmented } from './Pieces';

type Props = { account: Account; catalog: Catalog; meta?: GameMeta; order: (operation: string, body?: object) => Promise<boolean> };
const SHOW = ['liked', 'mine', 'all'] as const;
const PAGE = 60;

/** Affinity of each character and what every gift is worth to it. */
export default function BondsPanel(props: Props) {
  const [chosen, setChosen] = createSignal('');
  const [show, setShow] = createSignal<(typeof SHOW)[number]>('liked');
  const [points, setPoints] = createSignal('500');
  const [limit, setLimit] = createSignal(PAGE);
  const [busy, setBusy] = createSignal(false);
  const bonds = createMemo(() => [...(props.account.bonds ?? [])].sort((a, b) => b.level - a.level || b.value - a.value || a.id.localeCompare(b.id)));
  const bond = () => bonds().find((b) => b.id === chosen()) ?? bonds()[0];
  const person = (id: string) => props.account.characters.find((c) => c.id === id) ?? { id, name: id };
  const amounts = createMemo(() => new Map(props.account.items.map((i) => [i.id.toLowerCase(), i.amount])));
  const have = (g: GiftItem) => amounts().get(g.id.toLowerCase()) ?? 0;
  const worth = (g: GiftItem) => g.special[bond()?.id ?? ''] ?? g.points;
  const liked = (g: GiftItem) => worth(g) > g.points;
  const gifts = createMemo(() => (props.catalog.giftItems ?? []).filter((g) => (show() === 'all' ? true : show() === 'liked' ? liked(g) : have(g) > 0))
    .sort((a, b) => worth(b) - worth(a) || have(b) - have(a) || displayName(a).localeCompare(displayName(b))));
  const order = async (operation: string, body: object) => { setBusy(true); try { return await props.order(operation, body); } finally { setBusy(false); } };
  const validPoints = () => { const n = Number(points()); return Number.isInteger(n) && n >= 1 && n <= 1_000_000 ? n : 0; };

  return (
    <Show when={bond()} fallback={<section class="surface-card empty-state"><Heart size={28} /><h2>{t('bond.none')}</h2></section>}>{(b) => (
      <div class="bond-columns">
        <section class="surface-card bond-list"><For each={bonds()}>{(x) => (
          <button classList={{ 'is-active': x.id === b().id }} aria-pressed={x.id === b().id} data-element={elementOf(x.characterId)} onClick={() => { setChosen(x.id); setLimit(PAGE); }}>
            <Face c={person(x.characterId)} meta={props.meta} size={38} /><span>{displayName(person(x.characterId))}</span><b><Heart size={12} /> {x.level}</b></button>
        )}</For></section>
        <section class="surface-card content-card" data-element={elementOf(b().characterId)}>
          <div class="bond-head">
            <Face c={person(b().characterId)} meta={props.meta} size={64} />
            <div><h3>{displayName(person(b().characterId))}</h3><p>{t('bond.level', { n: b().level, max: b().maxLevel })}<Show when={b().need}> · {formatNumber(b().value)} / {formatNumber(b().need)}</Show></p>
              <div class="progress-track"><div class="progress-fill" style={{ width: `${b().need ? Math.min(100, (b().value / b().need) * 100) : 100}%` }} /></div>
              <Show when={b().blocked}><p class="bond-note">{t('bond.blocked')}</p></Show></div>
            <form class="bond-points" onSubmit={(e) => { e.preventDefault(); if (validPoints()) void order('bond', { id: b().id, amount: validPoints() }); }}>
              <label>{t('bond.points')}<input class="input-field compact" type="number" min="1" max="1000000" value={points()} onInput={(e) => setPoints(e.currentTarget.value)} /></label>
              <button class="secondary-button compact" disabled={busy() || !validPoints() || b().level >= b().maxLevel}><Plus size={14} /> {t('bond.add')}</button>
            </form>
          </div>
          <div class="toolbar"><Segmented options={SHOW} value={show()} change={(s) => { setShow(s); setLimit(PAGE); }} label={(s) => t(`bond.show.${s}`)} /><span class="result-count">{gifts().length}</span></div>
          <Show when={gifts().length} fallback={<div class="inline-empty"><Gift size={20} />{t('bond.noGifts')}</div>}>
            <div class="need-grid"><For each={gifts().slice(0, limit())}>{(g) => (
              <article class="need-card" data-quality={metaQuality(props.meta, 'items', g.id)}>
                <span class="gear-thumb"><Media src={metaIcon(props.meta, 'items', g.id)} alt="" fallback="?" /></span>
                <div><b title={displayName(g)}>{displayName(g)}</b><small class="gift-worth" classList={{ liked: liked(g) }}><Heart size={11} /> +{worth(g)} · {t('bond.have', { n: have(g) })}</small></div>
                <Show when={have(g) > 0} fallback={<Show when={g.canGive}><button class="quiet-button compact" disabled={busy()} title={t('bond.get')} onClick={() => void order('items', { id: g.id, amount: 1 })}><Plus size={13} /> {t('bond.get')}</button></Show>}>
                  <button class="secondary-button compact" disabled={busy() || b().level >= b().maxLevel} onClick={() => void order('gift', { id: b().id, item: g.id })}><Gift size={13} /> {t('bond.give')}</button></Show>
              </article>
            )}</For></div>
            <Show when={gifts().length > limit()}><div class="load-more"><button class="secondary-button" onClick={() => setLimit((n) => n + PAGE)}>{t('acc.showMore', { n: gifts().length - limit() })}</button></div></Show>
          </Show>
        </section>
      </div>
    )}</Show>
  );
}
