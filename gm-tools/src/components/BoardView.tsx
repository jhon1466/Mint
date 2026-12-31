import { For, Show, createMemo } from 'solid-js';

/** Rows and columns that have cells. -1 is no cell, 0 a free one, otherwise the number of the piece on it. */
export function trimBoard(rows: number[][] | null | undefined) {
  const all = rows ?? [];
  const columns = (all[0] ?? []).map((_, i) => i).filter((i) => all.some((r) => r[i] !== -1));
  return all.filter((r) => r.some((x) => x !== -1)).map((r) => columns.map((i) => r[i]));
}

/** Console of a character: a dark line separates the pieces, so each one reads as a single shape. */
export default function BoardView(props: { rows?: number[][] | null; size?: number }) {
  const board = createMemo(() => trimBoard(props.rows));
  const serials = createMemo(() => [...new Set(board().flat().filter((x) => x > 0))]);
  const edges = (cell: number, r: number, c: number) => {
    const other = (y: number, x: number) => cell > 0 && board()[y]?.[x] !== cell;
    return { t: other(r - 1, c), r: other(r, c + 1), b: other(r + 1, c), l: other(r, c - 1) };
  };
  return (
    <Show when={board().length}>
      <div class="board" style={{ '--cell': `${props.size ?? 26}px`, 'grid-template-columns': `repeat(${board()[0].length}, var(--cell))` }}>
        <For each={board()}>{(row, r) => <For each={row}>{(cell, c) => (
          <i classList={{ off: cell === -1, on: cell > 0, ...edges(cell, r(), c()) }} style={cell > 0 ? { '--tone': `${serials().indexOf(cell) % 2 ? 12 : 0}%` } : undefined} />
        )}</For>}</For>
      </div>
    </Show>
  );
}
