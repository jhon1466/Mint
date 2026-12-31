import type { Named } from './api';
import { currentLocale, lang, t, type MessageKey } from './i18n';

export type Quality = 'orange' | 'purple' | 'blue' | 'green' | 'white' | 'red' | 'unknown';
export type GameMetaEntry = { icon?: string | null; type?: string; quality?: string };
export type GameMeta = {
  items: Record<string, GameMetaEntry>;
  characters: Record<string, GameMetaEntry>;
  forks: Record<string, GameMetaEntry>;
  maxCharacterLevel?: number;
};

const EMPTY: GameMeta = { items: {}, characters: {}, forks: {}, maxCharacterLevel: 80 };
let loading: Promise<GameMeta> | undefined;

/** Icon and quality metadata extracted from the local 1.6.0 client. */
export function loadGameMeta(): Promise<GameMeta> {
  loading ??= fetch('/game/game-meta.json')
    .then((answer) => (answer.ok ? answer.json() as Promise<GameMeta> : EMPTY))
    .then((meta) => ({ ...EMPTY, ...meta }))
    .catch(() => EMPTY);
  return loading;
}

export function qualityLabel(quality: Quality): string {
  return t(`quality.${quality}` as MessageKey);
}

const QUALITY_RANK: Record<Quality, number> = { red: 7, orange: 6, purple: 5, blue: 4, green: 3, white: 2, unknown: 1 };

export function qualityRank(quality: Quality): number {
  return QUALITY_RANK[quality];
}

export function normalizeQuality(value?: string | null): Quality {
  const key = (value ?? '').toLowerCase().replace(/^eitemquality::item_quality_/, '').replace(/^item_quality_/, '');
  return key in QUALITY_RANK ? key as Quality : 'unknown';
}

export function metaQuality(meta: GameMeta | undefined, kind: 'items' | 'characters' | 'forks', id: string): Quality {
  return normalizeQuality(meta?.[kind]?.[id]?.quality);
}

export function metaType(meta: GameMeta | undefined, id: string): string | undefined {
  return meta?.items[id]?.type;
}

export function metaIcon(meta: GameMeta | undefined, kind: 'items' | 'characters' | 'forks', id: string): string | undefined {
  const icon = meta?.[kind]?.[id]?.icon;
  return icon ? `/game/${icon}` : undefined;
}

export type CategoryId = 'all' | 'consumables' | 'materials' | 'characters' | 'collectibles' | 'resources' | 'quests' | 'other';

export const CATEGORIES: { id: CategoryId; label: string; types: string[] }[] = [
  { id: 'all', label: 'Todo', types: [] },
  { id: 'consumables', label: 'Consumibles', types: ['CONSUMABLE', 'AUTO_USE', 'DEFENDATHENA_CONSUMABLE', 'TANKBATTLE_CONSUMABLE', 'TANKBATTLE_BULLET'] },
  { id: 'materials', label: 'Materiales', types: ['COOK_MATERIAL', 'COOK_BOOK', 'EQUIPMENT_MATERIAL', 'EQUIPMENT_CORE', 'FORK_MATERIAL', 'SEED', 'FRUIT', 'FLOWER', 'BIG_FLOWER', 'FISH_KEEP', 'LANDSPACE_CIRCLE', 'LANDSPACE_CIRCLE_BIG', 'LANDSPACE', 'LANDSPACE_BIG'] },
  { id: 'characters', label: 'Personajes', types: ['CHARACTER_FRAGMENT', 'CHARACTER_CARD', 'LIKEABILITY_GIFT'] },
  { id: 'collectibles', label: 'Coleccionables', types: ['FIGURES', 'MUSIC', 'SHOWCASE', 'FURNITURE', 'DECORATION', 'LOCKER_KEY', 'FASHION', 'GLIDE', 'VEHICLE_SKIN', 'GUN_SKIN', 'EQUIPMENT', 'WORLD_LAYOUT'] },
  { id: 'resources', label: 'Recursos', types: ['CAPITAL', 'LOTTERY', 'SHOP_POINT', 'DISCOUNT_CARD', 'EXCHANGE_TICKET', 'VEHICLE_ASSISTANT'] },
  { id: 'quests', label: 'Misiones', types: ['QUEST', 'IMPORTANT'] },
  { id: 'other', label: 'Otros', types: [] },
];

const ITEM_TYPE_LABEL: Record<string, string> = {
  CONSUMABLE: 'Consumible', AUTO_USE: 'Uso automático', FURNITURE: 'Mueble', QUEST: 'Objeto de misión',
  IMPORTANT: 'Importante', SHOWCASE: 'Vitrina', LOCKER_KEY: 'Llave de taquilla', COOK_MATERIAL: 'Ingrediente',
  COOK_BOOK: 'Receta', EQUIPMENT_CORE: 'Núcleo', EQUIPMENT_MATERIAL: 'Material de equipo', FORK_MATERIAL: 'Material de arma',
  LOTTERY: 'Lotería', CAPITAL: 'Capital', CHARACTER_FRAGMENT: 'Fragmento de personaje', CHARACTER_CARD: 'Carta de personaje',
  FIGURES: 'Figura', FLOWER: 'Flor', BIG_FLOWER: 'Flor grande', MUSIC: 'Música', LIKEABILITY_GIFT: 'Regalo de afinidad',
  SHOP_POINT: 'Punto de tienda', DECORATION: 'Decoración', SEED: 'Semilla', FRUIT: 'Fruta', FISH_KEEP: 'Pez',
  LANDSPACE: 'Terreno', LANDSPACE_BIG: 'Terreno grande', DISCOUNT_CARD: 'Tarjeta de descuento', EXCHANGE_TICKET: 'Boleto de cambio',
  DEFENDATHENA_CONSUMABLE: 'Consumible de defensa', TANKBATTLE_CONSUMABLE: 'Consumible de tanque', TANKBATTLE_BULLET: 'Proyectil de tanque',
  VEHICLE_ASSISTANT: 'Asistente de vehículo', WORLD_LAYOUT: 'Diseño de mundo',
};

export function typeLabel(type?: string): string {
  if (!type) return t('type.none');
  if (lang() === 'es' && ITEM_TYPE_LABEL[type]) return ITEM_TYPE_LABEL[type];
  return type.toLowerCase().replace(/_/g, ' ').replace(/^\w/, (c) => c.toUpperCase());
}

export function itemCategory(type?: string): Exclude<CategoryId, 'all'> {
  const key = (type ?? '').toUpperCase();
  const category = CATEGORIES.find((entry) => entry.id !== 'all' && entry.id !== 'other' && entry.types.includes(key));
  return (category?.id ?? 'other') as Exclude<CategoryId, 'all'>;
}

export function categoryLabel(id: CategoryId): string {
  return t(`cat.${id}` as MessageKey);
}

export function displayName(item: Named): string {
  return item.name && item.name !== item.id ? item.name : item.id;
}

export function formatNumber(value: number): string {
  return value.toLocaleString(currentLocale());
}

export function formatUptime(seconds?: number): string {
  if (!seconds || seconds < 0) return '—';
  const days = Math.floor(seconds / 86400);
  const hours = Math.floor((seconds % 86400) / 3600);
  const minutes = Math.floor((seconds % 3600) / 60);
  if (days) return `${days}d ${hours}h`;
  if (hours) return `${hours}h ${minutes}m`;
  return `${minutes}m`;
}
