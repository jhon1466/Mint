import { Show, createEffect, createSignal, on } from 'solid-js';

type Props = {
  src?: string;
  alt?: string;
  fallback?: string;
  class?: string;
};

/** Game image with a text fallback for the few entries without an extracted icon. */
export default function Media(props: Props) {
  const [broken, setBroken] = createSignal(false);
  createEffect(on(() => props.src, () => setBroken(false)));

  return (
    <Show
      when={props.src && !broken()}
      fallback={<span class={`media-fallback ${props.class ?? ''}`} aria-hidden="true">{props.fallback ?? '?'}</span>}
    >
      <img class={props.class ?? 'media-img'} src={props.src} alt={props.alt ?? ''} loading="lazy" draggable={false} onError={() => setBroken(true)} />
    </Show>
  );
}
