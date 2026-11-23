// DNF_ScriptViewer 뷰어 — 브라우저 기능만 짧게 (계산은 모두 C#)

// 요소 안에서 마우스 가로 위치의 비율(0~1) — 타임라인 클릭 시각 계산용
export function fractionX(el, clientX) {
  const r = el.getBoundingClientRect();
  return r.width > 0 ? Math.min(1, Math.max(0, (clientX - r.left) / r.width)) : 0;
}

// ---- 영상 (로컬 파일만: 브라우저 안에서 재생, 어디에도 올리지 않음) ----

// 파일 선택 → 영상에 연결. 메타데이터를 읽으면 C#에 파일 이름과 길이(ms)를 알림
export function bindVideoFile(inputEl, videoEl, dotnet) {
  inputEl.addEventListener('change', () => {
    const f = inputEl.files && inputEl.files[0];
    if (!f) return;
    if (videoEl.dataset.url) URL.revokeObjectURL(videoEl.dataset.url);
    const url = URL.createObjectURL(f);
    videoEl.dataset.url = url;
    videoEl.addEventListener('loadedmetadata',
      () => dotnet.invokeMethodAsync('OnVideoLoaded', f.name, Math.round(videoEl.duration * 1000)), { once: true });
    videoEl.src = url;
  });
}

export function videoSeek(videoEl, ms) {
  if (videoEl.src) videoEl.currentTime = Math.max(0, ms) / 1000;
}

export function videoPlay(videoEl, rate) {
  if (!videoEl.src) return;
  videoEl.playbackRate = rate;
  videoEl.play();
}

export function videoPause(videoEl) {
  videoEl.pause();
}

export function videoTimeMs(videoEl) {
  return Math.round(videoEl.currentTime * 1000);
}

// 재생 위치(비율)가 가로 스크롤 영역 밖이면 보이도록 스크롤
export function keepInView(scrollEl, frac) {
  const x = frac * scrollEl.scrollWidth;
  const left = scrollEl.scrollLeft, w = scrollEl.clientWidth;
  if (x < left || x > left + w - 20) scrollEl.scrollLeft = Math.max(0, x - w * 0.2);
}
