// DNF_ScriptViewer 뷰어 — 브라우저 기능만 짧게 (계산은 모두 C#)

// ---- 데이터 폴더 (브라우저 폴더 열기: 고른 폴더 안의 파일만 읽기 전용으로) ----

let dataDir = null;

export function canPickFolder() {
  return typeof window.showDirectoryPicker === 'function';
}

// 폴더를 고르면 이름을, 취소하면 null
export async function pickDataFolder() {
  try {
    dataDir = await window.showDirectoryPicker({ id: 'dsv-data', mode: 'read' });
    return dataDir.name;
  } catch (e) {
    if (e.name === 'AbortError') return null;
    throw e;
  }
}

// Data 기준 상대 경로("Input/combo_1.xml")의 텍스트. 없으면 null. 상위·빈 경로 조각은 거부
export async function readDataFile(path) {
  if (!dataDir) return null;
  const parts = path.split('/');
  if (parts.some(p => p === '' || p === '.' || p === '..')) return null;
  try {
    let dir = dataDir;
    for (const p of parts.slice(0, -1)) dir = await dir.getDirectoryHandle(p);
    const fh = await dir.getFileHandle(parts[parts.length - 1]);
    return await (await fh.getFile()).text();
  } catch (e) {
    if (e.name === 'NotFoundError' || e.name === 'TypeMismatchError') return null;
    throw e;
  }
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

// 타임라인 눈금 줄: 누르거나 끌면 그 위치(비율 0~1)로 이동. 끄는 동안은 화면 갱신마다 한 번만 알림
export function bindScrub(el, dotnet) {
  let pending = null, scheduled = false, dragging = false;
  const frac = e => {
    const r = el.getBoundingClientRect();
    return r.width > 0 ? Math.min(1, Math.max(0, (e.clientX - r.left) / r.width)) : 0;
  };
  const flush = () => {
    scheduled = false;
    if (pending !== null) { dotnet.invokeMethodAsync('OnScrub', pending); pending = null; }
  };
  const push = e => {
    pending = frac(e);
    if (!scheduled) { scheduled = true; requestAnimationFrame(flush); }
  };
  el.addEventListener('pointerdown', e => {
    if (e.button !== 0) return;
    dragging = true;
    el.setPointerCapture(e.pointerId);
    e.preventDefault();
    push(e);
  });
  el.addEventListener('pointermove', e => { if (dragging) push(e); });
  const end = e => { if (!dragging) return; dragging = false; el.releasePointerCapture(e.pointerId); };
  el.addEventListener('pointerup', end);
  el.addEventListener('pointercancel', end);
}

// 재생 위치(비율)가 가로 스크롤 영역 밖이면 보이도록 스크롤
export function keepInView(scrollEl, frac) {
  const x = frac * scrollEl.scrollWidth;
  const left = scrollEl.scrollLeft, w = scrollEl.clientWidth;
  if (x < left || x > left + w - 20) scrollEl.scrollLeft = Math.max(0, x - w * 0.2);
}
