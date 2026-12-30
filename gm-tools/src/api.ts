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
};
export type Summary = { uid: string; name: string; level: number; characters: number; online: boolean; kind: string; quest: string };
export type GmStatus = { uptimeSeconds: number; database: string; accounts: number; online: string | null };
export type GmOperation = { operation: string; body?: object };
export type Batch = (operations: GmOperation[]) => Promise<boolean>;
export type Account = {
  summary: Summary; exp: number; completedQuests: number; teleports: number;
  characters: (Named & { level: number; breakthrough: number; awaken: number })[];
  items: (Named & { amount: number })[];
  fashions: (Named & { characterId: string })[];
  vehicles: (Named & { vehicleId: string })[];
  forks: (Named & { serial: number; level: number; owner?: string })[];
  quests: { id: string; tracked: boolean }[];
};

export const gm = <T>(method: 'GET' | 'POST' | 'DELETE', path: string, body?: object) => invoke<T>('gm_request', { method, path, body });
export const label = (x: Named) => (x.name && x.name !== x.id ? `${x.name} · ${x.id}` : x.id);
export type Notify = (text: string, error?: boolean) => void;
