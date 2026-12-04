import { useEffect, useId, useLayoutEffect, useRef, useState, type KeyboardEvent, type ReactNode } from "react";
import { IconButton } from "./ui";

/** Keep actions mounted so a selected action can open its confirmation dialog. */
export function ActionMenu({ label, children }: { label: string; children: ReactNode }) {
  const [open, setOpen] = useState(false);
  const id = useId();
  const wrapper = useRef<HTMLDivElement>(null);
  const panel = useRef<HTMLDivElement>(null);
  const lastOnOpen = useRef(false);

  function trigger() {
    return wrapper.current?.querySelector<HTMLButtonElement>(".action-menu__trigger");
  }

  function items() {
    return Array.from(panel.current?.querySelectorAll<HTMLElement>("button:enabled, a[href]") ?? []);
  }

  function close() {
    trigger()?.focus({ preventScroll: true });
    setOpen(false);
  }

  useLayoutEffect(() => {
    if (!open) return;
    const popup = panel.current!;
    popup.showPopover?.();
    function position() {
      const anchor = trigger()?.getBoundingClientRect();
      if (!anchor) return;
      const bounds = popup.getBoundingClientRect();
      const inset = 8;
      const gap = 4;
      const below = window.innerHeight - anchor.bottom - inset;
      const above = anchor.top - inset;
      const placeAbove = below < bounds.height + gap && above > below;
      popup.style.maxHeight = Math.max(0, (placeAbove ? above : below) - gap) + "px";
      popup.style.left = Math.max(inset, Math.min(window.innerWidth - bounds.width - inset, anchor.right - bounds.width)) + "px";
      popup.style.top = (placeAbove ? Math.max(inset, anchor.top - popup.offsetHeight - gap) : anchor.bottom + gap) + "px";
    }
    position();
    const choices = items();
    (lastOnOpen.current ? choices.at(-1) : choices[0])?.focus({ preventScroll: true });
    lastOnOpen.current = false;
    window.addEventListener("resize", position);
    window.addEventListener("scroll", position, true);
    return () => {
      popup.hidePopover?.();
      popup.style.maxHeight = "";
      window.removeEventListener("resize", position);
      window.removeEventListener("scroll", position, true);
    };
  }, [open]);

  useEffect(() => {
    if (!open) return;
    function outside(event: Event) {
      if (!wrapper.current?.contains(event.target as Node)) setOpen(false);
    }
    document.addEventListener("pointerdown", outside);
    document.addEventListener("focusin", outside);
    return () => {
      document.removeEventListener("pointerdown", outside);
      document.removeEventListener("focusin", outside);
    };
  }, [open]);

  function handleKey(event: KeyboardEvent<HTMLDivElement>) {
    if (!event.currentTarget.contains(event.target as Node)) return;
    if (event.key === "Escape") {
      event.preventDefault();
      event.stopPropagation();
      close();
      return;
    }
    const choices = items();
    const i = choices.indexOf(document.activeElement as HTMLElement);
    if (event.key === "Tab" && (event.shiftKey ? i === 0 : i === choices.length - 1)) {
      if (event.shiftKey) event.preventDefault();
      close();
      return;
    }
    if (!choices.length) return;
    const next = event.key === "ArrowDown" ? (i + 1) % choices.length
      : event.key === "ArrowUp" ? (i - 1 + choices.length) % choices.length
      : event.key === "Home" ? 0 : event.key === "End" ? choices.length - 1 : undefined;
    if (next !== undefined) {
      event.preventDefault();
      choices[next]?.focus();
    }
  }

  return (
    <div className="action-menu" ref={wrapper}>
      <IconButton className="action-menu__trigger" label={label} icon="more"
        aria-expanded={open} aria-controls={id} onClick={() => setOpen(!open)}
        onKeyDown={event => {
          if (event.key !== "ArrowDown" && event.key !== "ArrowUp") return;
          event.preventDefault();
          lastOnOpen.current = event.key === "ArrowUp";
          setOpen(true);
        }} />
      <div id={id} ref={panel} className="action-menu__panel"
        popover={typeof HTMLElement.prototype.showPopover === "function" ? "manual" : undefined} hidden={!open}
        role="group" aria-label={label} onKeyDown={handleKey}
        onClickCapture={event => {
          const item = (event.target as Element).closest("button:enabled, a[href]");
          if (item && event.currentTarget.contains(item)) close();
        }}>
        {children}
      </div>
    </div>
  );
}
