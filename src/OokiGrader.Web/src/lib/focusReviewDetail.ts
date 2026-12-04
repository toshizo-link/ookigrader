/** Move to a newly chosen question or paper only after an explicit selection. */
export function focusReviewDetail(target: { current: HTMLElement | null }) {
  requestAnimationFrame(() => {
    const element = target.current;
    if (!element) return;
    element.focus({ preventScroll: true });
    const { top } = element.getBoundingClientRect();
    if (top < 64 || top > window.innerHeight * 0.45) {
      element.scrollIntoView?.({ block: "start", behavior: "instant" });
    }
  });
}
