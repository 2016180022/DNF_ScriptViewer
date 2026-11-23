// DNF_ScriptViewer 뷰어 — 브라우저 기능만 짧게 (계산은 모두 C#)

// 요소 안에서 마우스 가로 위치의 비율(0~1) — 타임라인 클릭 시각 계산용
export function fractionX(el, clientX) {
  const r = el.getBoundingClientRect();
  return r.width > 0 ? Math.min(1, Math.max(0, (clientX - r.left) / r.width)) : 0;
}

// 재생 위치(비율)가 가로 스크롤 영역 밖이면 보이도록 스크롤
export function keepInView(scrollEl, frac) {
  const x = frac * scrollEl.scrollWidth;
  const left = scrollEl.scrollLeft, w = scrollEl.clientWidth;
  if (x < left || x > left + w - 20) scrollEl.scrollLeft = Math.max(0, x - w * 0.2);
}
