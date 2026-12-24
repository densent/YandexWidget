(() => {
  "use strict";

  const tauri = window.__TAURI__;
  const invoke = tauri && tauri.core && tauri.core.invoke;
  const listen = tauri && tauri.event && tauri.event.listen;

  const widget = document.getElementById("widget");
  const cover = document.getElementById("cover");
  const coverImg = document.getElementById("cover-img");
  const coverPlaceholder = document.getElementById("cover-placeholder");
  const trackText = document.getElementById("track-text");
  const titleEl = document.getElementById("title");
  const artistEl = document.getElementById("artist");
  const prevBtn = document.getElementById("btn-prev");
  const playBtn = document.getElementById("btn-play");
  const nextBtn = document.getElementById("btn-next");
  const chevronBtn = document.getElementById("btn-chevron");
  const waveCanvas = document.getElementById("wave");
  const waveCtx = waveCanvas.getContext("2d");

  const WAVE_WIDTH = 104;
  const WAVE_HEIGHT = 28;
  const WAVE_BARS = 24;

  let state = null;
  let appliedCover = null;

  // ---------------------------------------------------------------------
  // Waveform (ported from Controls/WaveformView.cs)
  // ---------------------------------------------------------------------

  let waveHasTrack = false;
  let waveIsPlaying = false;
  let waveIsLight = false;
  let waveVisible = false;
  let waveLevel = 0;
  let waveTime = 0;
  let waveLastTick = 0;
  let waveRaf = 0;

  function clamp(value, min, max) {
    return Math.min(max, Math.max(min, value));
  }

  function targetLevel() {
    if (!waveHasTrack) return 0;
    return waveIsPlaying ? 1 : 0.52;
  }

  function parseHex(hex) {
    const value = parseInt(hex.slice(1), 16);
    return { r: (value >> 16) & 0xff, g: (value >> 8) & 0xff, b: value & 0xff };
  }

  function lerpColor(fromHex, toHex, amount) {
    const from = parseHex(fromHex);
    const to = parseHex(toHex);
    const r = Math.round(from.r + (to.r - from.r) * amount);
    const g = Math.round(from.g + (to.g - from.g) * amount);
    const b = Math.round(from.b + (to.b - from.b) * amount);
    return `rgb(${r}, ${g}, ${b})`;
  }

  function shapeAt(index, time) {
    const x = (index + 0.5) / WAVE_BARS;
    const envelope = 0.58 + 0.42 * Math.sin(Math.PI * x);
    const a = 0.26 * Math.sin(time * 5.1 + index * 0.83);
    const b = 0.18 * Math.sin(time * 3.3 - index * 1.41 + 1.2);
    const c = 0.11 * Math.sin(time * 8.6 + index * 0.37 + 0.4);
    const d = 0.09 * Math.cos(index * 2.15 - time * 2.7);
    return clamp((0.62 + a + b + c + d) * envelope, 0.14, 1.0);
  }

  function drawWave() {
    const dpr = window.devicePixelRatio || 1;
    const pixelWidth = Math.max(1, Math.round(WAVE_WIDTH * dpr));
    const pixelHeight = Math.max(1, Math.round(WAVE_HEIGHT * dpr));
    if (waveCanvas.width !== pixelWidth || waveCanvas.height !== pixelHeight) {
      waveCanvas.width = pixelWidth;
      waveCanvas.height = pixelHeight;
    }

    waveCtx.setTransform(dpr, 0, 0, dpr, 0, 0);
    waveCtx.clearRect(0, 0, WAVE_WIDTH, WAVE_HEIGHT);

    const step = WAVE_WIDTH / WAVE_BARS;
    const barWidth = Math.min(2.7, step * 0.58);
    const radius = barWidth / 2;
    const minHeight = 2.4;
    const maxHeight = Math.max(minHeight, WAVE_HEIGHT - 4);

    const level = clamp(waveLevel, 0, 1);
    const idleColor = waveIsLight ? "#8F8F8F" : "#585858";
    const dimColor = waveIsLight ? "#D3A76B" : "#8C6C47";
    const hotColor = waveIsLight ? "#C07A16" : "#F2B263";
    const glow = clamp((level - 0.2) / 0.8, 0, 1);

    waveCtx.fillStyle = !waveHasTrack ? idleColor : lerpColor(dimColor, hotColor, glow);

    const animating = waveHasTrack && level > 0.6;
    const time = animating ? waveTime : 0;

    for (let i = 0; i < WAVE_BARS; i++) {
      const shape = shapeAt(i, time);
      const barHeight = minHeight + (maxHeight - minHeight) * level * shape;
      const x = i * step + (step - barWidth) / 2;
      const y = (WAVE_HEIGHT - barHeight) / 2;
      waveCtx.beginPath();
      waveCtx.roundRect(x, y, barWidth, barHeight, radius);
      waveCtx.fill();
    }
  }

  function tickWave(now) {
    waveRaf = 0;
    const dt = clamp((now - waveLastTick) / 1000, 0, 0.1);
    waveLastTick = now;

    const target = targetLevel();
    const speed = waveIsPlaying ? 7.5 : 5.0;
    waveLevel += (target - waveLevel) * (1 - Math.exp(-speed * dt));

    if (waveIsPlaying) {
      waveTime += dt;
    }

    if (!waveIsPlaying && Math.abs(waveLevel - target) < 0.003) {
      waveLevel = target;
      drawWave();
      return;
    }

    drawWave();
    waveRaf = requestAnimationFrame(tickWave);
  }

  function ensureWaveLoop() {
    const shouldRun =
      waveVisible && (waveIsPlaying || Math.abs(waveLevel - targetLevel()) > 0.003);

    if (shouldRun && !waveRaf) {
      waveLastTick = performance.now();
      waveRaf = requestAnimationFrame(tickWave);
    } else if (!shouldRun && waveRaf) {
      cancelAnimationFrame(waveRaf);
      waveRaf = 0;
    }

    if (!shouldRun) {
      drawWave();
    }
  }

  // ---------------------------------------------------------------------
  // State rendering
  // ---------------------------------------------------------------------

  function applyState(next) {
    if (!next) return;
    state = next;

    const mode = next.mode || "expanded";
    widget.dataset.mode = mode;
    widget.dataset.theme = next.isLight ? "light" : "dark";
    widget.dataset.playing = next.hasTrack && next.isPlaying ? "true" : "false";
    widget.style.setProperty("--surface", next.surface || "#1C1C1C");
    widget.style.setProperty("--border", next.border || "#404040");

    titleEl.textContent = next.title || "Яндекс Музыка";
    artistEl.textContent = next.artist || "";

    // Cover: real artwork when available, placeholder otherwise.
    if (next.cover && next.cover !== appliedCover) {
      coverImg.src = next.cover;
      coverImg.classList.remove("hidden");
      coverPlaceholder.classList.add("hidden");
      appliedCover = next.cover;
    } else if (!next.cover) {
      if (appliedCover !== null) {
        coverImg.removeAttribute("src");
      }
      coverImg.classList.add("hidden");
      coverPlaceholder.classList.remove("hidden");
      appliedCover = null;
    }

    prevBtn.disabled = !next.canPrev;
    nextBtn.disabled = !next.canNext;

    const showChevron = mode !== "mini" && !!next.canExpand;
    chevronBtn.classList.toggle("hidden", !showChevron);

    if (next.hasTrack) {
      playBtn.setAttribute("aria-label", next.isPlaying ? "Пауза" : "Воспроизвести");
    } else {
      playBtn.setAttribute("aria-label", "Открыть Яндекс Музыку");
    }

    waveHasTrack = !!next.hasTrack;
    waveIsPlaying = !!(next.hasTrack && next.isPlaying);
    waveIsLight = !!next.isLight;
    waveVisible = mode === "expanded";
    ensureWaveLoop();
  }

  // ---------------------------------------------------------------------
  // Commands
  // ---------------------------------------------------------------------

  function command(name) {
    if (!invoke) return Promise.resolve();
    return invoke(name).catch(() => {});
  }

  function wireEvents() {
    cover.addEventListener("click", () => command("open_player"));
    trackText.addEventListener("click", () => command("open_player"));
    waveCanvas.addEventListener("click", () => command("open_player"));

    prevBtn.addEventListener("click", () => {
      if (!prevBtn.disabled) command("prev");
    });
    playBtn.addEventListener("click", () => command("play_pause"));
    nextBtn.addEventListener("click", () => {
      if (!nextBtn.disabled) command("next");
    });
    chevronBtn.addEventListener("click", () => {
      if (!chevronBtn.classList.contains("hidden")) command("toggle_layout");
    });

    // Keep the widget feeling like part of the taskbar: no browser context
    // menu, no text selection, no drag ghost, no autoscroll on middle click.
    window.addEventListener("contextmenu", (event) => event.preventDefault());
    window.addEventListener("dragstart", (event) => event.preventDefault());
    window.addEventListener("mousedown", (event) => {
      if (event.button === 1) event.preventDefault();
    });
    window.addEventListener("resize", () => drawWave());
  }

  async function start() {
    wireEvents();

    if (!invoke) {
      // Opened directly in a browser for layout debugging.
      applyState({
        mode: "expanded",
        hasTrack: false,
        isPlaying: false,
        canPrev: false,
        canNext: false,
        canExpand: true,
        title: "Яндекс Музыка",
        artist: "Приложение не запущено",
        cover: null,
        isLight: false,
        surface: "#1C1C1C",
        border: "#404040",
      });
      return;
    }

    if (listen) {
      await listen("widget-state", (event) => applyState(event.payload));
    }

    try {
      const initial = await invoke("get_state");
      applyState(initial);
      await invoke("frontend_ready");
      const settled = await invoke("get_state");
      applyState(settled);
    } catch (error) {
      // Keep the default idle rendering if the backend is unavailable.
    }
  }

  start();
})();
