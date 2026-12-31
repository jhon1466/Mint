import { For, Show, createEffect, createMemo, createSignal } from 'solid-js';
import { Check, Gift, Target, X } from 'lucide-solid';
import { gm, type Account, type Batch, type Catalog, type Need, type Notify } from '../api';
import { displayName, formatNumber, metaIcon, metaQuality, type GameMeta } from '../game';
import { elementOf } from '../gear';
import { t, type MessageKey } from '../i18n';
import { guideOf, planOf, progressOf, savePlan, toggleGoal, type Goal } from '../planner';
import Media from './Media';
import { Face } from './Pieces';

type Props = { account: Account; catalog: Catalog; meta?: GameMeta; batch: Batch; notify: Notify; openBuilds: () => void };

/** Characters chosen as goals, and the materials that all of them still need against the one bag of the account. */
export default function PlannerPanel(props: Props) {
  const [needs, setNeeds] = createSignal<Need[]>([]);
  const [busy, setBusy] = createSignal(false);
  const uid = createMemo(() => props.account.summary.uid);
  const plan = () => planOf(uid());
  const chosen = createMemo(() => plan().characters.map((id) => props.catalog.characters.find((c) => c.id === id)).filter((c) => !!c));
  const rest = createMemo(() => props.catalog.characters.filter((c) => !plan().characters.includes(c.id) && (!c.protagonist || props.account.characters.some((o) => o.id === c.id)))
    .sort((a, b) => displayName(a).localeCompare(displayName(b))));
  const setGoal = (change: Partial<Goal>) => savePlan(uid(), { ...plan(), goal: { ...plan().goal, ...change } });

  let asked = 0;
  createEffect(() => {
    const { characters, goal } = plan(), account = props.account; // the bag changes what is missing
    const turn = ++asked;
    if (!characters.length) { setNeeds([]); return; }
    const query = new URLSearchParams({ ids: characters.join(','), level: `${goal.level}`, ability: `${goal.ability}`, fork: `${goal.fork}`, module: `${goal.module}`, extras: `${goal.extras}` });
    void gm<Need[]>('GET', `accounts/${account.summary.uid}/needs?${query}`).then((n) => { if (turn === asked) setNeeds(n); }, (e) => { if (turn === asked) props.notify(String(e), true); });
  });
  const missing = createMemo(() => needs().filter((n) => n.need > n.owned));
  const giveMissing = async () => {
    setBusy(true);
    try { await props.batch(missing().map((n) => ({ operation: 'items', body: { id: n.id, amount: n.need - n.owned } }))); } finally { setBusy(false); }
  };
  const field = (key: 'level' | 'ability' | 'fork' | 'module', min: number, max: number) => (
    <label class="goal-field"><span>{t(`plan.${key}` as MessageKey)}</span>
      <input class="input-field" type="number" min={min} max={max} value={plan().goal[key]} onChange={(e) => {
        const value = Math.min(max, Math.max(min, Math.round(Number(e.currentTarget.value)) || min));
        e.currentTarget.value = `${value}`;
        setGoal({ [key]: value });
      }} /></label>
  );

  return (
    <div class="planner-columns">
      <section class="surface-card content-card">
        <div class="content-heading"><div><h3>{t('plan.goals')}</h3><p>{t('plan.goals.desc')}</p></div></div>
        <div class="goal-fields">{field('level', 1, props.meta?.maxCharacterLevel ?? 80)}{field('ability', 1, 10)}{field('fork', 1, 80)}{field('module', 0, 20)}</div>
        <label class="check-chip"><input type="checkbox" checked={plan().goal.extras} onChange={(e) => setGoal({ extras: e.currentTarget.checked })} />{t('plan.extras')}</label>
        <div class="goal-list">
          <For each={chosen()} fallback={<div class="inline-empty"><Target size={20} />{t('plan.empty')} <button class="quiet-button compact" onClick={() => props.openBuilds()}>{t('tab.builds')}</button></div>}>{(c) => {
            const progress = () => { const g = guideOf(props.catalog, c!.id); return g && progressOf(props.account, g); };
            const own = () => props.account.characters.find((o) => o.id === c!.id);
            return (
              <div class="goal-row" data-element={elementOf(c!.id)}>
                <Face c={c!} meta={props.meta} size={40} />
                <div><b>{displayName(c!)}</b><small><Show when={own()} fallback={t('sheet.notOwned')}>{(o) => <>{t('acc.levelShort', { n: o().level })}<Show when={progress()}>{(p) => <> · {t('sheet.modules')} {p().pieces + (p().core ? 1 : 0)}/{p().total + 1}</>}</Show></>}</Show></small></div>
                <Show when={progress()?.done}><span class="done-badge"><Check size={13} /> {t('build.done')}</span></Show>
                <button class="icon-quiet" title={t('plan.remove')} aria-label={`${t('plan.remove')}: ${displayName(c!)}`} onClick={() => toggleGoal(uid(), c!.id)}><X size={15} /></button>
              </div>
            );
          }}</For>
        </div>
        <h4 class="mini-title">{t('plan.add')}</h4>
        <div class="face-picker"><For each={rest()}>{(c) => <button title={displayName(c)} aria-label={displayName(c)} data-element={elementOf(c.id)} onClick={() => toggleGoal(uid(), c.id)}><Face c={c} meta={props.meta} size={44} /></button>}</For></div>
      </section>

      <section class="surface-card content-card">
        <div class="content-heading"><div><h3>{t('plan.materials')}</h3><p>{t('plan.materials.desc')}</p></div>
          <button class="primary-button" disabled={busy() || !missing().length} onClick={() => void giveMissing()}><Gift size={15} /> {t('plan.giveMissing', { n: missing().length })}</button></div>
        <Show when={needs().length} fallback={<div class="inline-empty"><Check size={20} />{plan().characters.length ? t('plan.nothing') : t('plan.choose')}</div>}>
          <div class="need-grid"><For each={needs()}>{(n) => (
            <article class="need-card" classList={{ ok: n.owned >= n.need }} data-quality={metaQuality(props.meta, 'items', n.id)}>
              <span class="gear-thumb"><Media src={metaIcon(props.meta, 'items', n.id)} alt="" fallback="?" /></span>
              <div><b title={displayName(n)}>{displayName(n)}</b><small>{formatNumber(n.owned)} / {formatNumber(n.need)}</small>
                <div class="progress-track"><div class="progress-fill" style={{ width: `${Math.min(100, (n.owned / n.need) * 100)}%` }} /></div></div>
              <strong>{n.owned >= n.need ? <Check size={15} /> : `−${formatNumber(n.need - n.owned)}`}</strong>
            </article>
          )}</For></div>
          <p class="fine-print">{t('plan.note')}</p>
        </Show>
      </section>
    </div>
  );
}
