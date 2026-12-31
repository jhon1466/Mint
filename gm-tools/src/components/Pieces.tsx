import { For, Show, type JSX } from 'solid-js';
import type { Named } from '../api';
import { displayName, metaIcon, metaQuality, type GameMeta } from '../game';
import { art, attribute, attributeText, elementIcon, elementOf, useGear } from '../gear';
import { t, type MessageKey } from '../i18n';
import Media from './Media';

export function Face(props: { c: Named; meta?: GameMeta; size?: number }) {
  return <span class="face" style={{ '--face': `${props.size ?? 44}px` }}><Media src={metaIcon(props.meta, 'characters', props.c.id)} alt="" fallback={displayName(props.c).slice(0, 1)} /></span>;
}

export function ElementTag(props: { id: string }) {
  useGear();
  return <Show when={elementOf(props.id)}>{(e) => <span class="element-tag"><Show when={elementIcon(e())}>{(src) => <img src={src()} alt="" />}</Show>{t(`element.${e()}` as MessageKey)}</span>}</Show>;
}

export function ForkThumb(props: { id: string; name?: string; level?: number; meta?: GameMeta; big?: boolean }) {
  return (
    <span class="gear-thumb" classList={{ big: props.big }} data-quality={metaQuality(props.meta, 'forks', props.id)} title={props.name}>
      <Media src={metaIcon(props.meta, 'forks', props.id)} alt={props.name ?? ''} fallback="?" /><Show when={props.level !== undefined}><small>{props.level}</small></Show>
    </span>
  );
}

export function ModuleThumb(props: { id: string; level?: number }) {
  const gear = useGear();
  const info = () => gear().modules[props.id];
  return (
    <span class="gear-thumb" data-quality={info()?.quality} title={info()?.name}>
      <Media src={art(info()?.icon)} alt="" fallback="?" /><Show when={props.level !== undefined}><small>{props.level}</small></Show>
    </span>
  );
}

export function StatRow(props: { id: string; value: number; soft?: boolean }) {
  return (
    <div class="stat-row" classList={{ soft: props.soft }}>
      <Show when={art(attribute(props.id).icon)} fallback={<i />}>{(src) => <img src={src()} alt="" />}</Show>
      <span>{attribute(props.id).name}</span><b>{attributeText(props.id, props.value)}</b>
    </div>
  );
}

export function ElementFilter(props: { value: string; change: (value: string) => void }) {
  const gear = useGear();
  return (
    <For each={gear().elements}>{(e) => (
      <button class="element-chip" classList={{ 'is-active': props.value === e.id }} aria-pressed={props.value === e.id} onClick={() => props.change(props.value === e.id ? '' : e.id)}>
        <img src={elementIcon(e.id)} alt="" />{t(`element.${e.id}` as MessageKey)}
      </button>
    )}</For>
  );
}

export function Segmented<T extends string>(props: { options: readonly T[]; value: T; label: (option: T) => JSX.Element; change: (option: T) => void }) {
  return (
    <div class="segmented"><For each={props.options}>{(o) => (
      <button classList={{ 'is-active': props.value === o }} aria-pressed={props.value === o} onClick={() => props.change(o)}>{props.label(o)}</button>
    )}</For></div>
  );
}
