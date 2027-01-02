import { invoke } from '@tauri-apps/api/core';

export type Settings = { serverVersion?: string; gameDir: string; autoUpdate: boolean; account: 'story' | 'new' | 'old' };
export type Status = {
  appVersion: string; settings: Settings; installed: boolean; running: boolean; busyPorts: number[];
  gameFound: boolean; available?: string; dataDir: string; startupError?: string;
};
export type Named = { id: string; name: string };
export type Item = Named & { type: string; max: number };
export type Catalog = {
  items: Item[]; forks: Named[];
  characters: (Named & { protagonist: boolean; maxBreakthrough: number; maxAwaken: number })[];
  fashions: (Named & { characterId: string })[];
  vehicles: (Named & { vehicleId: string })[];
  maxRoleLevel: number; teleports: number;
  guides?: Guide[]; giftItems?: GiftItem[]; modules?: { id: string; core: boolean; quality: string; maxLevel: number; cells: number }[];
  missions?: Mission[]; // servers before 0.2.7 do not send it
};
export type Guide = {
  id: string; forks: string[]; core: string; coreMain: string[]; attributes: string[]; pieces: string[]; board: number[][];
  level: number; forkLevel: number; moduleLevel: number; abilities: Record<string, number>;
};
export type GiftItem = Named & { points: number; special: Record<string, number>; unlimited: boolean; canGive: boolean };
export type GearModule = { id: string; serial: number; owner?: string | null; core: boolean; level: number; maxLevel: number; main: GearValue[]; extra: GearValue[] };
export type Bond = { id: string; characterId: string; level: number; maxLevel: number; value: number; need: number; blocked: boolean };
export type Need = Named & { need: number; owned: number };
export type Mission = Named & { kind: string; played: boolean; doubts: string[]; reachable: boolean };
export type Summary = { uid: string; name: string; level: number; characters: number; online: boolean; kind: string; quest: string };
export type GmStatus = { uptimeSeconds: number; database: string; accounts: number; online: string | null };
export type GmOperation = { operation: string; body?: object };
export type Batch = (operations: GmOperation[]) => Promise<boolean>;
export type GearValue = { name: string; value: number };
export type Account = {
  summary: Summary; exp: number; teleports: number;
  characters: (Named & {
    level: number; breakthrough: number; awaken: number;
    // The sheet; servers before 0.2.7 do not send it.
    effects?: number[]; abilities?: Record<string, { level: number; max: number }>;
    stats?: { hp: number; atk: number; def: number; added: Record<string, number> } | null;
    modules?: GearModule[];
    board?: number[][] | null;
  })[];
  items: (Named & { amount: number })[];
  fashions: (Named & { characterId: string })[];
  vehicles: (Named & { vehicleId: string })[];
  forks: (Named & { serial: number; level: number; star?: number; breakthrough?: number; owner?: string })[];
  quests: { id: string; name?: string; tracked: boolean }[];
  missions?: Record<string, 'done' | 'doing'>;
  modules?: GearModule[]; teams?: { name: string; characters: string[] }[]; activeTeam?: number; bonds?: Bond[];
};

export const gm = <T>(method: 'GET' | 'POST' | 'DELETE', path: string, body?: object) => invoke<T>('gm_request', { method, path, body });
export const label = (x: Named) => (x.name && x.name !== x.id ? `${x.name} · ${x.id}` : x.id);
export type Notify = (text: string, error?: boolean) => void;
