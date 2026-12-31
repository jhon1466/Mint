import { For, Show, createMemo, createSignal, type JSX } from 'solid-js';
import { ArrowLeft, Check, ChevronLeft, ChevronRight, ChevronsUp, Plus, Wand2, X } from 'lucide-solid';
import type { Account, Guide } from '../api';
import { displayName, metaIcon, metaQuality, type GameMeta } from '../game';
import { art, elementIcon, elementOf, useGear, type GearAbility } from '../gear';
import { t, type MessageKey } from '../i18n';
import BoardView, { trimBoard } from './BoardView';
import Media from './Media';
import { StatRow } from './Pieces';
import type { Character } from './CharacterCard';

type Props = {
  c: Character; fork?: Account['forks'][number]; meta?: GameMeta; busy: boolean;
  weapons: Account['forks']; guide?: Guide; nameOf: (id: string) => string;
  maxLevel: number; maxBreakthrough: number; maxAwaken: number;
  order: (operation: string, body: object) => Promise<boolean>;
  back: () => void; move: (step: number) => void;
};

/** What is being typed stays until it is applied or another character is opened. */
function NumberField(props: { label: string; saved: number; min: number; max: number; busy: boolean; apply: (value: number) => Promise<boolean> }) {
  const [typed, setTyped] = createSignal<string>();
  const text = () => typed() ?? String(props.saved);
  const ready = () => {
    const value = Number(text());
    return text().trim() !== '' && Number.isInteger(value) && value >= props.min && value <= props.max && value !== props.saved;
  };
  const submit = async (e: Event) => {
    e.preventDefault();
    if (ready() && await props.apply(Number(text()))) setTyped(undefined);
  };
  return (
    <form class="sheet-field" onSubmit={(e) => void submit(e)}>
      <label><span>{props.label}</span><input class="input-field" type="number" min={props.min} max={props.max} value={text()} onInput={(e) => setTyped(e.currentTarget.value)} /></label>
      <small>/ {props.max}</small>
      <button class="quiet-button compact" disabled={props.busy || !ready()} aria-label={`${t('sheet.apply')} ${props.label}`}><Check size={14} /></button>
    </form>
  );
}

const Card = (props: { title: string; note?: JSX.Element; children: JSX.Element }) => (
  <section class="sheet-card"><header><h4>{props.title}</h4><Show when={props.note}><small>{props.note}</small></Show></header>{props.children}</section>
);

export default function CharacterSheet(props: Props) {
  const gear = useGear();
  const info = () => gear().characters[props.c.id];
  const modules = () => props.c.modules ?? [];
  const drives = () => modules().filter((m) => !m.core);
  const added = createMemo(() => Object.entries(props.c.stats?.added ?? {}).filter(([, v]) => v > 0));
  const abilities = (kind: GearAbility['kind']) => (info()?.abilities ?? []).filter((a) => a.kind === kind && props.c.abilities?.[a.id]);
  const cells = createMemo(() => trimBoard(props.c.board).flat().filter((x) => x !== -1));
  const raise = (ability: string, level: number) => props.order('character-ability', { id: props.c.id, ability, level });
  const chosen = () => props.c.effects ?? Array.from({ length: props.c.awaken }, (_, i) => i + 1);

  return (
    <div class="sheet" data-element={elementOf(props.c.id)}>
      <header class="sheet-head">
        <button class="sheet-nav" onClick={() => props.back()} aria-label={t('sheet.back')} title={t('sheet.back')}><ArrowLeft size={20} /></button>
        <span class="sheet-face"><Media src={metaIcon(props.meta, 'characters', props.c.id)} alt="" fallback={displayName(props.c).slice(0, 1)} /></span>
        <div class="sheet-title">
          <h3>{displayName(props.c)}</h3>
          <Show when={elementOf(props.c.id)}>{(e) => <p><Show when={elementIcon(e())}>{(src) => <img src={src()} alt="" />}</Show>{t(`element.${e()}` as MessageKey)}</p>}</Show>
        </div>
        <button class="sheet-nav" onClick={() => props.move(-1)} aria-label={t('sheet.previous')} title={t('sheet.previous')}><ChevronLeft size={20} /></button>
        <button class="sheet-nav" onClick={() => props.move(1)} aria-label={t('sheet.next')} title={t('sheet.next')}><ChevronRight size={20} /></button>
      </header>

      <div class="sheet-columns">
        <div class="sheet-stack">
          <Card title={t('sheet.progress')}>
            <NumberField label={t('acc.level')} saved={props.c.level} min={1} max={props.maxLevel} busy={props.busy} apply={(level) => props.order('character-level', { id: props.c.id, level })} />
            <NumberField label={t('acc.breakthrough')} saved={props.c.breakthrough} min={0} max={props.maxBreakthrough} busy={props.busy} apply={(breakthrough) => props.order('character-breakthrough', { id: props.c.id, breakthrough })} />
            <NumberField label={t('acc.awaken')} saved={props.c.awaken} min={0} max={props.maxAwaken} busy={props.busy} apply={(awaken) => props.order('character-awaken', { id: props.c.id, awaken })} />
          </Card>
          <Show when={props.c.stats}>{(s) => (
            <Card title={t('sheet.stats')}>
              <StatRow id="HPMaxAdd" value={s().hp} /><StatRow id="AtkAdd" value={s().atk} /><StatRow id="DefAdd" value={s().def} />
            </Card>
          )}</Show>
          <Show when={added().length}>
            <Card title={t('sheet.fromGear')}><For each={added()}>{([id, value]) => <StatRow id={id} value={value} soft />}</For></Card>
          </Show>
        </div>

        <div class="sheet-stack">
          <Card title={t('sheet.weapon')}>
            <Show when={props.fork} fallback={<p class="sheet-empty">{t('sheet.noWeapon')}</p>}>{(f) => (
              <div class="sheet-weapon">
                <span class="gear-thumb big" data-quality={metaQuality(props.meta, 'forks', f().id)}><Media src={metaIcon(props.meta, 'forks', f().id)} alt="" fallback="?" /></span>
                <div><b>{displayName(f())}</b><small>{t('acc.levelShort', { n: f().level })}<Show when={f().star}> · {t('sheet.star', { n: f().star! })}</Show></small></div>
              </div>
            )}</Show>
            <Show when={props.weapons.some((w) => w.owner !== props.c.id)}>
              <select class="input-field sheet-select" disabled={props.busy} aria-label={t('gear.changeWeapon')} value="" onChange={(e) => { const serial = Number(e.currentTarget.value); e.currentTarget.value = ''; if (serial) void props.order('equip-fork', { id: props.c.id, serial }); }}>
                <option value="">{t('gear.changeWeapon')}</option>
                <For each={props.weapons.filter((w) => w.owner !== props.c.id)}>{(w) => <option value={w.serial}>{displayName(w)} · {t('acc.levelShort', { n: w.level })}{w.owner ? ` · ${props.nameOf(w.owner)}` : ''}</option>}</For>
              </select>
            </Show>
          </Card>
          <Show when={cells().length}>
            <Card title={t('sheet.board')} note={`${cells().filter((x) => x > 0).length} / ${cells().length}`}>
              <BoardView rows={props.c.board} />
              <div class="sheet-actions">
                <Show when={props.guide}><button class="secondary-button compact" disabled={props.busy} title={t('build.apply.help')} onClick={() => void props.order('build', { id: props.c.id, parts: ['modules'] })}><Wand2 size={14} /> {t('build.fit')}</button></Show>
                <button class="quiet-button compact" disabled={props.busy || !modules().length} onClick={() => void props.order('clear-modules', { id: props.c.id })}>{t('gear.clear')}</button>
              </div>
            </Card>
          </Show>
          <Show when={abilities('skill').length}>
            <Card title={t('sheet.abilities')}>
              <For each={(['skill', 'passive', 'city'] as const).flatMap((k) => abilities(k))}>{(a) => {
                const now = () => props.c.abilities?.[a.id] ?? { level: 0, max: 0 };
                return (
                  <div class="ability-row">
                    <span class="ability-icon" classList={{ locked: now().level === 0 }}><Media src={art(a.icon)} alt="" fallback="·" /></span>
                    <div><b title={a.name}>{a.name || a.id}</b><small>{t(`sheet.kind.${a.kind}` as MessageKey)}</small></div>
                    <span class="ability-level">{now().level}<small> / {now().max}</small></span>
                    <button class="quiet-button compact" title={t('sheet.raise')} aria-label={`${t('sheet.raise')}: ${a.name}`} disabled={props.busy || now().level >= now().max} onClick={() => void raise(a.id, now().level + 1)}><Plus size={14} /></button>
                    <button class="quiet-button compact" title={t('sheet.raiseMax')} aria-label={`${t('sheet.raiseMax')}: ${a.name}`} disabled={props.busy || now().level >= now().max} onClick={() => void raise(a.id, now().max)}><ChevronsUp size={14} /></button>
                  </div>
                );
              }}</For>
            </Card>
          </Show>
          <Show when={info()?.awaken.length}>
            <Card title={t('acc.awaken')} note={`${props.c.awaken} / ${props.maxAwaken}`}>
              <div class="awaken-row"><For each={info()!.awaken}>{(e, i) => <span classList={{ on: chosen().includes(i() + 1) }} title={e.name}><Media src={art(e.icon)} alt={e.name} fallback="·" /></span>}</For></div>
            </Card>
          </Show>
        </div>

        <div class="sheet-modules">
          <For each={modules()} fallback={<p class="sheet-empty wide">{t('sheet.noModules')}</p>}>{(m) => (
            <section class="sheet-card module-card">
              <header>
                <span class="gear-thumb" data-quality={gear().modules[m.id]?.quality}><Media src={art(gear().modules[m.id]?.icon)} alt="" fallback="?" /><small>{m.level}</small></span>
                <h4>{gear().modules[m.id]?.name || m.id}</h4>
                <button class="icon-quiet" disabled={props.busy} title={t('gear.remove')} aria-label={`${t('gear.remove')}: ${gear().modules[m.id]?.name || m.id}`} onClick={() => void props.order('remove-module', { serial: m.serial })}><X size={14} /></button>
              </header>
              <For each={m.main}>{(a) => <StatRow id={a.name} value={a.value} />}</For>
              <Show when={m.extra.length}><hr /></Show>
              <For each={m.extra}>{(a) => <StatRow id={a.name} value={a.value} soft />}</For>
            </section>
          )}</For>
          <Show when={modules().length && !drives().length}><p class="sheet-empty wide">{t('sheet.onlyCore')}</p></Show>
        </div>
      </div>
    </div>
  );
}
