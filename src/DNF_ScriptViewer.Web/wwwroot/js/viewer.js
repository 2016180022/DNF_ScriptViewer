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

// ---- 영상: 유튜브 원작 녹화 (일부 공개 영상, Segments 영상 Source) ----
// - 개인정보 보호 모드(youtube-nocookie)로 재생. 유튜브 조작 버튼·키보드는 끄고 뷰어 재생 바로만 조작. 녹화가 무음이라 음소거
// - 이동은 프레임(약 17ms) 단위로 화면이 바뀜

let ytApi = null; // IFrame API 스크립트 로드 (한 번만)
let yt = null;    // { player, id }

function loadYouTubeApi() {
  if (ytApi) return ytApi;
  ytApi = new Promise((resolve, reject) => {
    if (window.YT && window.YT.Player) { resolve(window.YT); return; }
    const prev = window.onYouTubeIframeAPIReady;
    window.onYouTubeIframeAPIReady = () => { if (prev) prev(); resolve(window.YT); };
    const s = document.createElement('script');
    s.src = 'https://www.youtube.com/iframe_api';
    s.onerror = () => { ytApi = null; reject(new Error('유튜브 플레이어 스크립트를 불러오지 못함')); };
    document.head.appendChild(s);
  });
  return ytApi;
}

// container(Blazor가 그린 빈 칸) 안에 플레이어를 만듦. 같은 영상이 이미 있으면 그대로 씀.
// 유튜브는 처음 이동할 때 재생을 시작하므로, 준비되면 한 번 재생했다가 멈춰 '정지 상태'로 만들어 둠
export async function ytLoad(container, videoId) {
  if (!/^[A-Za-z0-9_-]{11}$/.test(videoId)) throw new Error('유튜브 영상 ID 형식이 아님');
  if (yt && yt.id === videoId && container.contains(yt.player.getIframe())) return;
  ytDestroy();
  const YT = await loadYouTubeApi();
  const host = document.createElement('div'); // 플레이어가 이 div를 iframe으로 바꿈 (Blazor가 그린 칸은 건드리지 않음)
  container.appendChild(host);
  await new Promise((resolve, reject) => {
    let primed = false;
    // 브라우저가 자동 재생을 막아 '한 번 재생'이 안 되면 그대로 씀 (첫 재생 버튼부터 정상 동작)
    const fallback = setTimeout(() => {
      if (primed) return;
      primed = true;
      yt = { player, id: videoId };
      resolve();
    }, 8000);
    const player = new YT.Player(host, {
      host: 'https://www.youtube-nocookie.com',
      videoId,
      width: '100%',
      height: '100%',
      playerVars: { controls: 0, disablekb: 1, fs: 0, rel: 0, iv_load_policy: 3, playsinline: 1 },
      events: {
        onReady: () => { player.mute(); player.playVideo(); },
        onStateChange: e => {
          if (!primed && e.data === YT.PlayerState.PLAYING) {
            primed = true;
            clearTimeout(fallback);
            player.pauseVideo();
            player.seekTo(0, true);
            yt = { player, id: videoId };
            resolve();
          }
        },
        onError: e => {
          clearTimeout(fallback);
          if (yt && yt.player === player) yt = null;
          try { player.destroy(); } catch { /* 이미 없어진 플레이어 */ }
          if (primed) return; // 준비가 끝난 뒤의 오류는 플레이어만 정리 (이후 ytSeek 등은 아무것도 하지 않음)
          primed = true;
          reject(new Error('유튜브 재생 오류 ' + e.data + ' (공개 범위·퍼가기 허용 확인)')); },
      },
    });
  });
}

export function ytDestroy() {
  if (!yt) return;
  try { yt.player.destroy(); } catch { /* 이미 없어진 플레이어 */ }
  yt = null;
}

// 정지 중이면 정지를 유지한 채 그 시각 화면으로
export function ytSeek(ms) {
  if (!yt) return;
  const playing = yt.player.getPlayerState() === window.YT.PlayerState.PLAYING;
  yt.player.seekTo(Math.max(0, ms) / 1000, true);
  if (!playing) yt.player.pauseVideo();
}

export function ytPlay(rate) {
  if (!yt) return;
  yt.player.setPlaybackRate(rate);
  yt.player.playVideo();
}

export function ytPause() {
  if (yt) yt.player.pauseVideo();
}

export function ytTimeMs() {
  return yt ? Math.round(yt.player.getCurrentTime() * 1000) : 0;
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
