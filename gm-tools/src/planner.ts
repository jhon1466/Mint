import { createSignal } from 'solid-js';
import type { Account, Catalog, Guide } from './api';

/** Something the tool remembers on this PC. It never goes to the account of the game. */
export function remembered<T>(key: string, initial: T) {
  const read = (): T => {
    try { const saved = window.localStorage.getItem(key); return saved ? JSON.parse(saved) as T : initial; } catch { return initial; }
  };
  const [value, setValue] = createSignal<T>(read(), { equals: false });
  return [value, (next: T) => {
    setValue(() => next);
    try { window.localStorage.setItem(key, JSON.stringify(next)); } catch { /* private window */ }
  }] as const;
}

export type Goal = { level: number; ability: number; fork: number; module: number; extras: boolean };
export type Plan = { characters: string[]; goal: Goal };
export const DEFAULT_GOAL: Goal = { level: 80, ability: 10, fork: 80, module: 20, extras: true };
const [plans, setPlans] = remembered<Record<string, Plan>>('mint.gm.plans', {});
export const planOf = (uid: string): Plan => plans()[uid] ?? { characters: [], goal: DEFAULT_GOAL };
export const savePlan = (uid: string, plan: Plan) => setPlans({ ...plans(), [uid]: plan });
export function toggleGoal(uid: string, id: string) {
  const plan = planOf(uid);
  savePlan(uid, { ...plan, characters: plan.characters.includes(id) ? plan.characters.filter((c) => c !== id) : [...plan.characters, id] });
}

export const guideOf = (catalog: Catalog | undefined, id: string) => catalog?.guides?.find((g) => g.id === id);
const same = (a: string, b: string) => a.toLowerCase() === b.toLowerCase();

export type Progress = { level: boolean; abilities: boolean; fork: boolean; core: boolean; pieces: number; total: number; done: boolean };
/** How much of the recommended build a character wears. Pieces count by shape and quality, wherever they are. */
export function progressOf(account: Account, guide: Guide): Progress | undefined {
  const c = account.characters.find((x) => x.id === guide.id);
  if (!c) return undefined;
  const worn = (c.modules ?? []).filter((m) => !m.core).map((m) => m.id.toLowerCase());
  let pieces = 0;
  for (const piece of guide.pieces) {
    const at = worn.indexOf(piece.toLowerCase());
    if (at >= 0) { worn.splice(at, 1); pieces++; }
  }
  const fork = account.forks.find((f) => f.owner === c.id);
  const progress = {
    level: c.level >= guide.level,
    abilities: Object.entries(guide.abilities).every(([id, level]) => (c.abilities?.[id]?.level ?? 0) >= Math.min(level, c.abilities?.[id]?.max ?? level)),
    fork: !guide.forks.length || !!fork && same(fork.id, guide.forks[0]) && fork.level >= guide.forkLevel,
    core: (c.modules ?? []).some((m) => m.core && same(m.id, guide.core)),
    pieces, total: guide.pieces.length,
  };
  return { ...progress, done: progress.level && progress.abilities && progress.fork && progress.core && pieces === progress.total };
}
