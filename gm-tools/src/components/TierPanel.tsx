import { For, Show, createMemo, createSignal } from 'solid-js';
import { RotateCcw, X } from 'lucide-solid';
import type { Catalog, Named } from '../api';
import { displayName, type GameMeta } from '../game';
import { elementOf } from '../gear';
import { t } from '../i18n';
import { remembered } from '../planner';
import { ElementFilter, Face } from './Pieces';

const TIERS = ['S', 'A', 'B', 'C', 'D'] as const;
const [tiers, setTiers] = remembered<Record<string, string[]>>('mint.gm.tiers', {});

/** The own ranking of whoever uses the tool: a character is chosen and then the row where it goes. */
export default function TierPanel(props: { catalog: Catalog; meta?: GameMeta }) {
  const [held, setHeld] = createSignal('');
  const [element, setElement] = createSignal('');
  const everyone = createMemo(() => [...props.catalog.characters].sort((a, b) => displayName(a).localeCompare(displayName(b))));
  const visible = (id: string) => !element() || elementOf(id) === element();
  const row = (tier: string) => (tiers()[tier] ?? []).map((id) => everyone().find((c) => c.id === id)).filter((c): c is NonNullable<typeof c> => !!c && visible(c.id));
  const loose = createMemo(() => everyone().filter((c) => visible(c.id) && !TIERS.some((x) => tiers()[x]?.includes(c.id))));
  const place = (tier?: string) => {
    if (!held()) return;
    const next = Object.fromEntries(TIERS.map((x) => [x, (tiers()[x] ?? []).filter((id) => id !== held())]));
    if (tier) next[tier].push(held());
    setTiers(next);
    setHeld('');
  };
  const person = (c: Named) => (
    <button class="tier-face" classList={{ 'is-held': held() === c.id }} title={displayName(c)} aria-label={displayName(c)} aria-pressed={held() === c.id} data-element={elementOf(c.id)}
      onClick={(e) => { e.stopPropagation(); setHeld(held() === c.id ? '' : c.id); }}><Face c={c} meta={props.meta} size={54} /><small>{displayName(c)}</small></button>
  );
  return (
    <section class="surface-card content-card">
      <div class="content-heading"><div><h3>{t('tier.title')}</h3><p>{held() ? t('tier.place', { name: displayName(everyone().find((c) => c.id === held())!) }) : t('tier.desc')}</p></div>
        <button class="quiet-button" onClick={() => { setTiers({}); setHeld(''); }}><RotateCcw size={14} /> {t('tier.reset')}</button></div>
      <div class="chip-row char-filters"><ElementFilter value={element()} change={setElement} /></div>
      <div class="tier-list" classList={{ 'is-placing': !!held() }}>
        <For each={TIERS}>{(tier) => (
          <div class="tier-row" data-tier={tier} onClick={() => place(tier)}>
            <button class="tier-letter" disabled={!held()} aria-label={t('tier.putIn', { tier })}>{tier}</button>
            <div class="tier-people"><For each={row(tier)}>{person}</For></div>
          </div>
        )}</For>
      </div>
      <div class="tier-loose"><h4 class="mini-title">{t('tier.loose')}</h4>
        <Show when={held() && TIERS.some((x) => tiers()[x]?.includes(held()))}><button class="quiet-button compact" onClick={() => place()}><X size={13} /> {t('tier.takeOut')}</button></Show></div>
      <div class="tier-people"><For each={loose()}>{person}</For></div>
    </section>
  );
}
