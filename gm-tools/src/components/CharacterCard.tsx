import { For, Show } from 'solid-js';
import { Grid3x3, Plus } from 'lucide-solid';
import type { Account, Named } from '../api';
import { displayName, metaIcon, metaQuality, type GameMeta } from '../game';
import { art, elementIcon, elementOf, useGear } from '../gear';
import { t } from '../i18n';
import Media from './Media';

export type Character = Account['characters'][number];

/** One owned character: level, awakening, weapon, cartridge, modules and combat abilities. */
export default function CharacterCard(props: { c: Character; fork?: Account['forks'][number]; meta?: GameMeta; maxAwaken: number; open: () => void }) {
  const gear = useGear();
  const core = () => props.c.modules?.find((m) => m.core);
  const drives = () => props.c.modules?.filter((m) => !m.core).length ?? 0;
  const skills = () => (gear().characters[props.c.id]?.abilities ?? []).filter((a) => a.kind === 'skill' && props.c.abilities?.[a.id]);
  return (
    <button type="button" class="char-card" data-element={elementOf(props.c.id)} onClick={() => props.open()}>
      <span class="char-face"><Media src={metaIcon(props.meta, 'characters', props.c.id)} alt="" fallback={displayName(props.c).slice(0, 1)} /><b>{props.c.level}</b></span>
      <span class="char-body">
        <span class="char-name">{displayName(props.c)}<Show when={elementIcon(elementOf(props.c.id))}>{(src) => <img src={src()} alt="" />}</Show></span>
        <span class="char-dots" title={`${t('acc.awaken')} ${props.c.awaken}/${props.maxAwaken}`}><For each={Array.from({ length: props.maxAwaken })}>{(_, i) => <i classList={{ on: i() < props.c.awaken }} />}</For></span>
        <span class="char-gear">
          <span class="gear-thumb" data-quality={props.fork ? metaQuality(props.meta, 'forks', props.fork.id) : undefined} title={props.fork ? displayName(props.fork) : t('sheet.noWeapon')}>
            <Show when={props.fork}>{(f) => <><Media src={metaIcon(props.meta, 'forks', f().id)} alt="" fallback="?" /><small>{f().level}</small></>}</Show>
          </span>
          <span class="gear-thumb" data-quality={core() ? gear().modules[core()!.id]?.quality : undefined} title={core() ? gear().modules[core()!.id]?.name : t('sheet.noCore')}>
            <Show when={core()}>{(m) => <><Media src={art(gear().modules[m().id]?.icon)} alt="" fallback="?" /><small>{m().level}</small></>}</Show>
          </span>
          <span class="gear-count" title={t('sheet.modules')}><Grid3x3 size={16} />{drives()}</span>
          <span class="char-skills"><For each={skills()}>{(a) => (
            <span title={a.name}><Media src={art(a.icon)} alt="" fallback="·" /><b>{props.c.abilities![a.id].level}</b></span>
          )}</For></span>
        </span>
      </span>
    </button>
  );
}

/** A character that the account does not have yet. */
export function MissingCard(props: { c: Named; meta?: GameMeta; busy: boolean; give: () => void }) {
  useGear();
  return (
    <article class="char-card is-missing" data-element={elementOf(props.c.id)}>
      <span class="char-face"><Media src={metaIcon(props.meta, 'characters', props.c.id)} alt="" fallback={displayName(props.c).slice(0, 1)} /></span>
      <span class="char-body">
        <span class="char-name">{displayName(props.c)}<Show when={elementIcon(elementOf(props.c.id))}>{(src) => <img src={src()} alt="" />}</Show></span>
        <span class="char-note">{t('sheet.notOwned')}</span>
        <button type="button" class="quiet-button compact" disabled={props.busy} onClick={() => props.give()}><Plus size={14} /> {t('sheet.give')}</button>
      </span>
    </article>
  );
}
