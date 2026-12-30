// Only the marks move. Keep the scales and the measured positions readable
// throughout the reveal, even when changing between very different loads.
(() => {
  if (!window.IntersectionObserver || !Element.prototype.animate) return;
  const reduced = matchMedia("print, (prefers-reduced-motion: reduce)");
  const pending = new Set();
  const selector = ".plot svg, .bar";
  const visible = new IntersectionObserver(entries => {
    for (const { target, isIntersecting } of entries) {
      if (!isIntersecting || !pending.delete(target)) continue;
      visible.unobserve(target);
      if (reduced.matches) continue;
      const marks = target.querySelector(".measurements");
      (marks || target).animate(
        [{ clipPath: "inset(-10% 100% -10% 0)" }, { clipPath: "inset(-10% -2% -10% 0)" }],
        { duration: marks ? 410 : 260, easing: "cubic-bezier(.2,.65,.35,1)" }
      );
    }
  }, { threshold: 0.08 });

  function queue(root) {
    if (reduced.matches) return;
    for (const item of root.querySelectorAll(selector)) {
      pending.add(item);
      visible.observe(item);
    }
  }

  // Charts and burst bars are replaced on each selection. Release offscreen
  // elements from the previous selection before observing their replacements.
  let viewport = innerWidth;
  const replaced = new MutationObserver(records => {
    for (const item of pending) {
      if (item.isConnected) continue;
      visible.unobserve(item);
      pending.delete(item);
    }
    // A resize rebuilds the same plots. Keep the data visible while dragging.
    if (innerWidth === viewport) {
      for (const root of new Set(records.map(record => record.target))) queue(root);
    }
    viewport = innerWidth;
  });
  for (const root of document.querySelectorAll("#charts, #fate, #stages, #secondsPlot")) {
    replaced.observe(root, { childList: true });
  }
  queue(document);
})();
