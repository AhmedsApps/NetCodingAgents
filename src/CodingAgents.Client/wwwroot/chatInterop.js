// Keeps a log feed pinned to its newest entry, unless the user scrolled up to read older
// entries (then it leaves the position alone).
const pinned = new WeakMap();

export function trackPinned(el) {
  if (!el || pinned.has(el)) return;
  pinned.set(el, true);
  el.addEventListener('scroll', () => {
    pinned.set(el, el.scrollHeight - el.scrollTop - el.clientHeight < 80);
  });
}

export function scrollToEndIfPinned(el, force) {
  if (!el) return;
  if (force || pinned.get(el) !== false) el.scrollTop = el.scrollHeight;
}
