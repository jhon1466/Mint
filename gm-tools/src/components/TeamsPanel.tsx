import { For, Show, createMemo, createSignal } from 'solid-js';
import { Check, Plus, X } from 'lucide-solid';
import type { Account, Catalog } from '../api';
import { displayName, type GameMeta } from '../game';
import { elementIcon, elementOf } from '../gear';
import { t } from '../i18n';
import { ElementFilter, Face } from './Pieces';

type Props = { account: Account; catalog: Catalog; meta?: GameMeta; order: (operation: string, body?: object) => Promise<boolean> };
const TEAMS = 6, SIZE = 4;

/** The six teams of the game. A change is stored at once and the client shows it if it is open. */
export default function TeamsPanel(props: Props) {
  const [slot, setSlot] = createSignal<{ team: number; at: number }>();
  const [element, setElement] = createSignal('');
  const [busy, setBusy] = createSignal(false);
  const teams = createMemo(() => Array.from({ length: TEAMS }, (_, i) => props.account.teams?.[i] ?? { name: '', characters: [] as string[] }));
  const active = () => props.account.activeTeam ?? 0;
  const owned = (id?: string) => props.account.characters.find((c) => c.id === id);
  const order = async (operation: string, body: object) => { setBusy(true); try { return await props.order(operation, body); } finally { setBusy(false); } };
  const save = (index: number, characters: string[]) => order('team', { index, characters });

  const choose = async (id: string) => {
    const { team, at } = slot()!;
    const now = [...teams()[team].characters], from = now.indexOf(id);
    if (from >= 0 && now[at] !== undefined) [now[from], now[at]] = [now[at], now[from]];
    else if (from < 0 && at < now.length) now[at] = id;
    else if (from < 0) now.push(id);
    if (await save(team, now)) setSlot(undefined);
  };
  const candidates = createMemo(() => props.account.characters.filter((c) => !element() || elementOf(c.id) === element())
    .sort((a, b) => b.level - a.level || displayName(a).localeCompare(displayName(b))));

  return (
    <section class="surface-card content-card">
      <div class="content-heading"><div><h3>{t('team.title')}</h3><p>{t('team.desc')}</p></div></div>
      <div class="team-grid">
        <For each={Array.from({ length: TEAMS }, (_, i) => i)}>{(index) => {
          const team = () => teams()[index];
          return (
            <article class="team-card" classList={{ 'is-active': active() === index }}>
              <header>
                <input class="team-name" maxLength={20} aria-label={t('team.name')} placeholder={t('team.number', { n: index + 1 })} value={team().name}
                  onChange={(e) => void order('team', { index, name: e.currentTarget.value.trim() })} />
                <Show when={active() === index} fallback={<button class="quiet-button compact" disabled={busy() || !team().characters.length} onClick={() => void order('team-active', { index })}>{t('team.use')}</button>}>
                  <span class="done-badge"><Check size={13} /> {t('team.active')}</span></Show>
              </header>
              <div class="team-slots"><For each={Array.from({ length: SIZE }, (_, i) => i)}>{(at) => {
                const c = () => owned(team().characters[at]);
                const here = () => slot()?.team === index && slot()?.at === at;
                return (
                  <div class="team-slot" classList={{ 'is-open': here() }} data-element={elementOf(team().characters[at] ?? '')}>
                    <button class="team-face" disabled={busy()} aria-label={c() ? displayName(c()!) : t('team.empty')} onClick={() => setSlot(here() ? undefined : { team: index, at })}>
                      <Show when={c()} fallback={<Plus size={20} />}>{(who) => <Face c={who()} meta={props.meta} size={58} />}</Show>
                    </button>
                    <small><Show when={c()} fallback={t('team.empty')}>{(who) => <><Show when={elementIcon(elementOf(who().id))}>{(src) => <img src={src()} alt="" />}</Show>{displayName(who())}</>}</Show></small>
                    <Show when={c()}><button class="team-remove" disabled={busy() || active() === index && team().characters.length === 1} title={t('team.remove')} aria-label={`${t('team.remove')}: ${displayName(c()!)}`}
                      onClick={() => void save(index, team().characters.filter((_, i) => i !== at))}><X size={12} /></button></Show>
                  </div>
                );
              }}</For></div>
              <Show when={slot()?.team === index}>
                <div class="team-picker">
                  <div class="chip-row"><ElementFilter value={element()} change={setElement} /></div>
                  <div class="face-picker"><For each={candidates()}>{(c) => (
                    <button title={`${displayName(c)} · ${t('acc.levelShort', { n: c.level })}`} aria-label={displayName(c)} classList={{ used: team().characters.includes(c.id) }} data-element={elementOf(c.id)} disabled={busy()} onClick={() => void choose(c.id)}><Face c={c} meta={props.meta} size={44} /></button>
                  )}</For></div>
                </div>
              </Show>
            </article>
          );
        }}</For>
      </div>
    </section>
  );
}
