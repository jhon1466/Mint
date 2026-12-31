import { createSignal } from 'solid-js';

/** Names and images of the character sheet, taken from the tables of the client. */
export type GearAbility = { id: string; kind: 'skill' | 'passive' | 'city'; name: string; icon?: string | null };
export type GearMeta = {
  elements: { id: string; icon?: string | null }[];
  characters: Record<string, { element: string; abilities: GearAbility[]; awaken: { name: string; icon?: string | null }[] }>;
  modules: Record<string, { name: string; icon?: string | null; quality: string }>;
  attributes: Record<string, { name: string; icon?: string | null; percent: boolean }>;
};

const [gear, setGear] = createSignal<GearMeta>({ elements: [], characters: {}, modules: {}, attributes: {} });
let asked = false;
export function useGear() {
  if (!asked) {
    asked = true;
    void fetch('/game/gear-meta.json').then((r) => (r.ok ? r.json() as Promise<GearMeta> : undefined)).then((m) => m && setGear(m)).catch(() => { asked = false; });
  }
  return gear;
}

export const art = (icon?: string | null) => (icon ? `/game/${icon}` : undefined);
export const elementOf = (id: string) => gear().characters[id]?.element ?? '';
export const elementIcon = (element: string) => art(gear().elements.find((e) => e.id === element)?.icon);
export const attribute = (id: string) => gear().attributes[id] ?? { name: id, icon: undefined, percent: false };
/** Flat and percent versions share the name in the game: the sign tells them apart when there is no value beside. */
export const attributeLabel = (id: string) => (attribute(id).percent && ['AtkUp', 'DefUp', 'HPMaxUp'].includes(id) ? `${attribute(id).name} %` : attribute(id).name);
export const attributeText = (id: string, value: number) => attribute(id).percent
  ? `${(value * 100).toLocaleString(undefined, { maximumFractionDigits: 1 })} %` : Math.round(value).toLocaleString();
