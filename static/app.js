"use strict";

const $ = (id) => document.getElementById(id);
const els = {
  statusPill: $("statusPill"), statusText: $("statusText"),
  startBtn: $("startBtn"), muteBtn: $("muteBtn"), wakeBtn: $("wakeBtn"),
  micState: $("micState"), meter: $("meter"), meterFill: $("meterFill"), meterDb: $("meterDb"),
  cameraBtn: $("cameraBtn"), cameraVideo: $("cameraVideo"), cameraCanvas: $("cameraCanvas"), cameraEmpty: $("cameraEmpty"),
  cameraState: $("cameraState"), cameraValue: $("cameraValue"), cameraLive: $("cameraLive"),
  cameraSettings: $("cameraSettings"), cameraResolution: $("cameraResolution"),
  cameraFps: $("cameraFps"), cameraOrientation: $("cameraOrientation"), cameraQuality: $("cameraQuality"), qualityValue: $("qualityValue"),
  cameraMirror: $("cameraMirror"), cameraError: $("cameraError"),
  stateValue: $("stateValue"), rateValue: $("rateValue"), sentValue: $("sentValue"),
  alert: $("alert"), alertTitle: $("alertTitle"), alertText: $("alertText"), host: $("hostLabel"),
};

const RETRY_LIMIT = 5;
const RETRY_DELAYS = [600, 1200, 2000, 3000, 4000];
const HEARTBEAT_MS = 3000;
const STALL_MS = 9000;
const WAKE_PREF_KEY = "phonemic.wakeOn";

let ws = null;
let connectPromise = null;
let retryTimer = 0;
let retryAttempt = 0;
let heartbeatTimer = 0;
let lastAliveAt = 0;
let statsTimer = 0;

let stream = null;
let audioCtx = null;
let srcNode = null;
let analyser = null;
let sinkNode = null;
let workletNode = null;
let running = false;
let connecting = false;
let livePending = false;
let firstChunkTimer = 0;
let muted = false;
let clientRate = 48000;
let bytesSent = 0;
let startedAt = 0;
let meterRAF = 0;
let smoothDb = -100;

let wakeWanted = true;
let wakeLock = null;
let wakeVideo = null;
let wakePaint = 0;
let wakeRetryTimer = 0;
let wakeWatch = 0;

const camera = {
  active: false,
  starting: false,
  live: false,
  failed: false,
  stream: null,
  canvas: $("cameraCanvas"),
  ctx: null,
  orientation: "landscape",
  encoding: false,
  nextFrameAt: 0,
  timer: 0,
  fpsLimit: 30,
  quality: 0.75,
  sentTimes: [],
  sentBytes: 0,
  width: 1280,
  height: 720,
};
camera.ctx = camera.canvas.getContext("2d", { alpha: false, desynchronized: true });

function wantsStream() { return running || livePending || camera.active; }

function setPill(state, text) {
  els.statusPill.className = "status" + (state ? " " + state : "");
  els.statusText.textContent = text;
}

function showAlert(title, text) {
  els.alertTitle.textContent = title;
  els.alertText.textContent = text;
  els.alert.hidden = false;
}

function clearAlert() { els.alert.hidden = true; }

function showCameraError(text) {
  camera.failed = true;
  els.cameraError.textContent = text;
  els.cameraError.hidden = false;
  updateCameraUI();
}

function clearCameraError() {
  camera.failed = false;
  els.cameraError.hidden = true;
  els.cameraError.textContent = "";
}

function wsURL() {
  return (location.protocol === "https:" ? "wss://" : "ws://") + location.host + "/ws";
}

function sendHello() {
  try { ws?.send(JSON.stringify({ type: "hello", sampleRate: clientRate })); } catch (e) {}
}

function sendCameraState() {
  if (ws?.readyState === WebSocket.OPEN && camera.active) {
    try { ws.send(JSON.stringify({ type: "camera", enabled: true })); } catch (e) {}
  }
}

function updateConnectionUI() {
  if (running) {
    setPill("live", muted ? "Muted" : "Live");
    els.stateValue.textContent = muted ? "Muted" : "Live";
  } else if (camera.active) {
    setPill(camera.live ? "live" : "connecting", camera.live ? "Live" : "Connecting");
    els.stateValue.textContent = livePending ? "Connecting" : "Idle";
  } else if (livePending || connecting) {
    setPill("connecting", "Connecting");
    els.stateValue.textContent = "Connecting";
  } else {
    setPill("", "Idle");
    els.stateValue.textContent = "Idle";
  }
  updateCameraUI();
}

function openSocket() {
  if (ws?.readyState === WebSocket.OPEN) return Promise.resolve();
  const previous = ws;
  ws = null;
  try { previous?.close(); } catch (e) {}

  const socket = new WebSocket(wsURL());
  ws = socket;
  lastAliveAt = Date.now();
  setPill("connecting", "Connecting");

  return new Promise((resolve, reject) => {
    const timeout = setTimeout(() => {
      try { socket.close(); } catch (e) {}
      reject(new Error("timeout"));
    }, 8000);

    socket.onopen = () => {
      if (ws !== socket) return;
      clearTimeout(timeout);
      lastAliveAt = Date.now();
      retryAttempt = 0;
      sendHello();
      sendCameraState();
      startHeartbeat();
      updateConnectionUI();
      resolve();
    };
    socket.onmessage = (event) => {
      lastAliveAt = Date.now();
      try {
        const message = JSON.parse(event.data);
        if (message.type === "cameraError") {
          showCameraError(message.message || "The virtual camera is unavailable.");
          stopCamera();
        }
      } catch (e) {}
    };
    socket.onerror = () => {
      clearTimeout(timeout);
      if (ws === socket) reject(new Error("socket"));
    };
    socket.onclose = () => {
      clearTimeout(timeout);
      if (ws !== socket) return;
      ws = null;
      stopHeartbeat();
      if (!wantsStream()) return;
      setPill("connecting", "Reconnecting");
      scheduleReconnect();
    };
  });
}

function ensureConnected() {
  if (ws?.readyState === WebSocket.OPEN) return Promise.resolve();
  if (connectPromise) return connectPromise;
  connectPromise = openSocket().finally(() => { connectPromise = null; });
  return connectPromise;
}

function startHeartbeat() {
  stopHeartbeat();
  lastAliveAt = Date.now();
  heartbeatTimer = setInterval(() => {
    if (ws?.readyState !== WebSocket.OPEN) return;
    if (Date.now() - lastAliveAt > STALL_MS) {
      try { ws.close(); } catch (e) {}
      return;
    }
    try { ws.send(JSON.stringify({ type: "ping" })); } catch (e) {}
  }, HEARTBEAT_MS);
}

function stopHeartbeat() {
  clearInterval(heartbeatTimer);
  heartbeatTimer = 0;
}

function scheduleReconnect() {
  if (retryTimer || !wantsStream()) return;
  if (retryAttempt >= RETRY_LIMIT) {
    failConnection();
    return;
  }
  const delay = RETRY_DELAYS[Math.min(retryAttempt, RETRY_DELAYS.length - 1)];
  retryAttempt++;
  setPill("connecting", `Reconnecting ${retryAttempt}/${RETRY_LIMIT}`);
  retryTimer = setTimeout(() => {
    retryTimer = 0;
    if (!wantsStream()) return;
    ensureConnected().catch(() => scheduleReconnect());
  }, delay);
}

function retryNow() {
  clearTimeout(retryTimer);
  retryTimer = 0;
  retryAttempt = 0;
  if (wantsStream() && ws?.readyState !== WebSocket.OPEN) scheduleReconnect();
}

function failConnection() {
  stopHeartbeat();
  retryAttempt = 0;
  const hadCamera = camera.active;
  stopMicrophone();
  stopCamera();
  showAlert("Connection lost", hadCamera
    ? "Could not reconnect to your PC after five attempts. Check that Phonemic is running on the same Wi-Fi, then enable the streams again."
    : "Could not reconnect to your PC after five attempts. Check that Phonemic is running on the same Wi-Fi, then start the microphone again.");
  setPill("error", "Disconnected");
}

function maybeCloseSocket() {
  if (wantsStream() || !ws) return;
  const socket = ws;
  ws = null;
  try { socket.close(); } catch (e) {}
}

function newAudioContext() {
  const AudioContextClass = window.AudioContext || window.webkitAudioContext;
  try { return new AudioContextClass({ sampleRate: 48000, latencyHint: "interactive" }); }
  catch (e) { return new AudioContextClass(); }
}

function primeAudioContext() {
  if (!audioCtx || audioCtx.state === "closed") audioCtx = newAudioContext();
  if (audioCtx.state === "suspended") audioCtx.resume().catch(() => {});
}

function micErrorMessage(error) {
  switch (error && error.name) {
    case "NotAllowedError":
    case "SecurityError":
      return "Microphone permission was denied. Allow microphone access for this site and try again.";
    case "NotFoundError":
    case "DevicesNotFoundError":
      return "No microphone was found on this phone.";
    case "NotReadableError":
    case "TrackStartError":
      return "The microphone is busy in another app. Close that app and try again.";
    default:
      return (error && error.message) || "Could not start the microphone.";
  }
}

function sendAudio(buffer) {
  if (ws?.readyState !== WebSocket.OPEN) return;
  let pcm = buffer;
  if (muted) {
    const silent = new Int16Array(buffer.byteLength / 2);
    pcm = silent.buffer;
  }
  try {
    ws.send(pcm);
    bytesSent += pcm.byteLength;
    if (livePending) goLive();
  } catch (e) {}
}

function goLive() {
  if (!livePending) return;
  livePending = false;
  clearTimeout(firstChunkTimer);
  firstChunkTimer = 0;
  running = true;
  els.startBtn.textContent = "Stop microphone";
  els.startBtn.classList.add("live");
  els.muteBtn.disabled = false;
  els.micState.textContent = "Live";
  startedAt = Date.now();
  startStats();
  meterLoop();
  updateConnectionUI();
  syncWakeLock();
}

async function beginMicrophone() {
  clearAlert();
  primeAudioContext();
  els.startBtn.disabled = true;
  els.startBtn.textContent = "Starting…";
  setPill("connecting", "Connecting");

  if (!navigator.mediaDevices?.getUserMedia) {
    throw new Error("This browser does not expose microphone capture. Open the HTTPS page in Safari or Chrome.");
  }

  try {
    stream = await navigator.mediaDevices.getUserMedia({
      audio: {
        echoCancellation: $("echo").checked,
        noiseSuppression: $("noise").checked,
        autoGainControl: $("gain").checked,
      },
      video: false,
    });
  } catch (error) {
    throw new Error(micErrorMessage(error));
  }

  if (!audioCtx || audioCtx.state === "closed") audioCtx = newAudioContext();
  if (audioCtx.state !== "running") {
    try { await audioCtx.resume(); } catch (e) {}
  }
  if (audioCtx.state !== "running") {
    stream.getTracks().forEach((track) => track.stop());
    stream = null;
    throw new Error("The browser paused the audio engine. Tap Start microphone again.");
  }

  clientRate = audioCtx.sampleRate;
  els.rateValue.textContent = (clientRate / 1000).toFixed(1) + " kHz";
  srcNode = audioCtx.createMediaStreamSource(stream);
  analyser = audioCtx.createAnalyser();
  analyser.fftSize = 512;
  analyser.smoothingTimeConstant = 0.75;
  srcNode.connect(analyser);
  sinkNode = audioCtx.createGain();
  sinkNode.gain.value = 0;
  analyser.connect(sinkNode);
  sinkNode.connect(audioCtx.destination);

  livePending = true;

  try {
    await audioCtx.audioWorklet.addModule("/static/mic-worklet.js");
    workletNode = new AudioWorkletNode(audioCtx, "phonemic-mic");
    workletNode.port.onmessage = (event) => sendAudio(event.data);
    srcNode.connect(workletNode);
    workletNode.connect(sinkNode);
  } catch (e) {
    const processor = audioCtx.createScriptProcessor(2048, 1, 1);
    processor.onaudioprocess = (event) => {
      const input = event.inputBuffer.getChannelData(0);
      const pcm = new Int16Array(input.length);
      for (let i = 0; i < input.length; i++) {
        const value = Math.max(-1, Math.min(1, input[i]));
        pcm[i] = value < 0 ? value * 0x8000 : value * 0x7fff;
      }
      sendAudio(pcm.buffer);
    };
    srcNode.connect(processor);
    processor.connect(sinkNode);
    workletNode = processor;
  }

  ensureConnected().then(() => {
    if (!livePending || firstChunkTimer) return;
    firstChunkTimer = setTimeout(() => {
      if (!livePending) return;
      livePending = false;
      firstChunkTimer = 0;
      stopMicrophone();
      showAlert("No audio reached the PC", "The microphone opened but no audio was sent. Check the connection and start again.");
    }, 4000);
  }).catch(() => {
    showAlert("PC not reachable", "The microphone is open. Phonemic will retry while this page stays open.");
    scheduleReconnect();
  });
  els.startBtn.disabled = false;
  els.micState.textContent = "Connecting";
  updateConnectionUI();
  syncWakeLock();
}

function cleanupAudio() {
  try { workletNode?.disconnect?.(); workletNode?.port?.close?.(); } catch (e) {}
  try { srcNode?.disconnect(); analyser?.disconnect(); sinkNode?.disconnect(); } catch (e) {}
  try { stream?.getTracks().forEach((track) => track.stop()); } catch (e) {}
  workletNode = srcNode = analyser = sinkNode = stream = null;
  if (audioCtx?.state === "running") audioCtx.suspend().catch(() => {});
}

function stopMicrophone() {
  const wasActive = running || livePending || connecting;
  running = false;
  connecting = false;
  livePending = false;
  clearTimeout(firstChunkTimer);
  firstChunkTimer = 0;
  cleanupAudio();
  cancelAnimationFrame(meterRAF);
  meterRAF = 0;
  muted = false;
  bytesSent = 0;
  els.muteBtn.disabled = true;
  els.muteBtn.textContent = "Mute";
  els.startBtn.disabled = false;
  els.startBtn.textContent = "Start microphone";
  els.startBtn.classList.remove("live");
  els.micState.textContent = "Off";
  els.meterFill.style.width = "0%";
  els.meter.setAttribute("aria-valuenow", "0");
  els.meterDb.textContent = "−∞ dB";
  if (!wantsStream()) stopStats();
  updateConnectionUI();
  if (wasActive) syncWakeLock();
  maybeCloseSocket();
}

async function toggleMicrophone() {
  if (connecting) return;
  if (running || livePending) {
    stopMicrophone();
    return;
  }
  connecting = true;
  try {
    await beginMicrophone();
  } catch (error) {
    stopMicrophone();
    showAlert("Microphone unavailable", error.message);
    setPill("error", "Error");
  } finally {
    connecting = false;
    els.startBtn.disabled = false;
  }
}

function meterLoop() {
  if ((!running && !livePending) || !analyser) return;
  const data = new Uint8Array(analyser.fftSize);
  analyser.getByteTimeDomainData(data);
  let sum = 0;
  for (let i = 0; i < data.length; i++) {
    const value = (data[i] - 128) / 128;
    sum += value * value;
  }
  const db = 20 * Math.log10(Math.max(Math.sqrt(sum / data.length), 1e-6));
  smoothDb = db > smoothDb ? db : smoothDb * 0.86 + db * 0.14;
  const percent = Math.max(0, Math.min(100, ((smoothDb + 60) / 60) * 100));
  els.meterFill.style.width = percent.toFixed(1) + "%";
  els.meter.setAttribute("aria-valuenow", percent.toFixed(0));
  els.meterDb.textContent = smoothDb <= -59 ? "−∞ dB" : Math.round(smoothDb) + " dB";
  meterRAF = requestAnimationFrame(meterLoop);
}

function updateOutputCanvas() {
  const [width, height] = els.cameraResolution.value.split("x").map(Number);
  camera.orientation = els.cameraOrientation.value;
  camera.width = camera.orientation === "portrait" ? height : width;
  camera.height = camera.orientation === "portrait" ? width : height;
  camera.canvas.width = camera.width;
  camera.canvas.height = camera.height;
  els.cameraCanvas.parentElement.classList.toggle("portrait", camera.orientation === "portrait");
}

function updateQuality() {
  camera.quality = Number(els.cameraQuality.value) / 100;
  els.qualityValue.textContent = els.cameraQuality.value;
}

function updateCameraUI() {
  els.cameraState.textContent = camera.active ? (camera.failed ? "Error" : camera.live ? "Live" : "Connecting") : "Off";
  els.cameraValue.textContent = els.cameraState.textContent;
  els.cameraLive.hidden = !(camera.active && camera.live);
  els.cameraEmpty.hidden = camera.active;
  els.cameraVideo.hidden = true;
  els.cameraCanvas.hidden = !camera.active;
  els.cameraSettings.hidden = !camera.active;
  els.cameraBtn.textContent = camera.starting ? "Starting…" : camera.active ? "Disable rear camera" : "Enable rear camera";
  els.cameraBtn.disabled = camera.starting;
}

function drawCameraFrame() {
  if (!camera.active || !els.cameraVideo.videoWidth || !els.cameraVideo.videoHeight) return false;
  const sourceWidth = els.cameraVideo.videoWidth;
  const sourceHeight = els.cameraVideo.videoHeight;
  const sourceRatio = sourceWidth / sourceHeight;
  const rotate = camera.orientation === "portrait" && sourceRatio > 1;
  const drawWidth = rotate ? camera.canvas.height : camera.canvas.width;
  const drawHeight = rotate ? camera.canvas.width : camera.canvas.height;
  const targetRatio = drawWidth / drawHeight;
  let sx = 0, sy = 0, sw = sourceWidth, sh = sourceHeight;
  if (sourceRatio > targetRatio) {
    sw = sourceHeight * targetRatio;
    sx = (sourceWidth - sw) / 2;
  } else if (sourceRatio < targetRatio) {
    sh = sourceWidth / targetRatio;
    sy = (sourceHeight - sh) / 2;
  }

  camera.ctx.save();
  if (rotate) {
    camera.ctx.translate(camera.canvas.width / 2, camera.canvas.height / 2);
    camera.ctx.rotate(Math.PI / 2);
    camera.ctx.translate(-drawWidth / 2, -drawHeight / 2);
  }
  if (els.cameraMirror.checked) {
    camera.ctx.translate(drawWidth, 0);
    camera.ctx.scale(-1, 1);
  }
  camera.ctx.drawImage(els.cameraVideo, sx, sy, sw, sh, 0, 0, drawWidth, drawHeight);
  camera.ctx.restore();
  return true;
}

function cameraFrameLoop() {
  if (!camera.active) return;
  const now = performance.now();
  if (now < camera.nextFrameAt || camera.encoding || ws?.readyState !== WebSocket.OPEN || ws.bufferedAmount > 1000000) return;
  if (!drawCameraFrame()) return;
  camera.encoding = true;
  camera.canvas.toBlob((blob) => {
    camera.encoding = false;
    if (!blob || !camera.active || ws?.readyState !== WebSocket.OPEN) return;
    try {
      ws.send(blob);
      camera.live = true;
      camera.sentTimes.push(performance.now());
      camera.sentBytes += blob.size;
      camera.nextFrameAt = performance.now() + 1000 / camera.fpsLimit;
      updateCameraUI();
      updateConnectionUI();
    } catch (e) {}
  }, "image/jpeg", camera.quality);
}

async function startCamera() {
  if (camera.active || camera.starting) return;
  camera.starting = true;
  clearAlert();
  clearCameraError();
  updateCameraUI();

  try {
    const rearStream = await window.PhoneCam.openRearCamera({ width: 1920, height: 1080 });
    camera.stream = rearStream;
    els.cameraVideo.srcObject = rearStream;
    await els.cameraVideo.play().catch(() => {});
    camera.active = true;
    camera.live = false;
    camera.nextFrameAt = 0;
    camera.sentTimes = [];
    camera.sentBytes = 0;
    updateOutputCanvas();
    updateQuality();
    camera.fpsLimit = Number(els.cameraFps.value);
    els.cameraVideo.classList.toggle("mirrored", els.cameraMirror.checked);
    camera.timer = setInterval(cameraFrameLoop, 1000 / 30);
    updateCameraUI();
    updateConnectionUI();
    startStats();
    syncWakeLock();
    sendCameraState();
    ensureConnected().catch(() => {
      showCameraError("Camera preview is on, but the PC is unreachable. Phonemic will keep retrying.");
      scheduleReconnect();
    });
  } catch (error) {
    camera.stream?.getTracks().forEach((track) => track.stop());
    camera.stream = null;
    els.cameraVideo.srcObject = null;
    showCameraError(error.message || "Could not start the rear camera.");
    setPill(running ? "live" : "error", running ? "Live" : "Error");
  } finally {
    camera.starting = false;
    updateCameraUI();
  }
}

function stopCamera() {
  const wasActive = camera.active;
  camera.active = false;
  camera.live = false;
  clearInterval(camera.timer);
  camera.timer = 0;
  camera.encoding = false;
  try {
    if (ws?.readyState === WebSocket.OPEN) ws.send(JSON.stringify({ type: "camera", enabled: false }));
  } catch (e) {}
  camera.stream?.getTracks().forEach((track) => track.stop());
  camera.stream = null;
  els.cameraVideo.srcObject = null;
  els.cameraVideo.classList.remove("mirrored");
  camera.sentTimes = [];
  camera.sentBytes = 0;
  if (!wantsStream()) stopStats();
  updateCameraUI();
  updateConnectionUI();
  if (wasActive) syncWakeLock();
  maybeCloseSocket();
}

function startStats() {
  clearInterval(statsTimer);
  statsTimer = setInterval(updateStats, 700);
}

function stopStats() {
  clearInterval(statsTimer);
  statsTimer = 0;
  bytesSent = 0;
  els.sentValue.textContent = "0 KB";
}

function updateStats() {
  const now = performance.now();
  camera.sentTimes = camera.sentTimes.filter((stamp) => now - stamp < 1000);
  const totalBytes = bytesSent + camera.sentBytes;
  els.sentValue.textContent = totalBytes < 1048576
    ? (totalBytes / 1024).toFixed(0) + " KB"
    : (totalBytes / 1048576).toFixed(1) + " MB";
  camera.sentBytes = 0;
}

// ---------- screen wake lock ----------

function wakePref() {
  try {
    const stored = localStorage.getItem(WAKE_PREF_KEY);
    return stored === null ? true : stored === "1";
  } catch (e) { return true; }
}

function saveWakePref(on) {
  try { localStorage.setItem(WAKE_PREF_KEY, on ? "1" : "0"); } catch (e) {}
}

function wakeActive() { return !!(wakeLock || wakeVideo); }

function startFallbackWake() {
  if (wakeVideo) {
    wakeVideo.play().catch(() => {});
    return;
  }
  const canvas = document.createElement("canvas");
  canvas.width = canvas.height = 2;
  const context = canvas.getContext("2d");
  if (!context || !canvas.captureStream) return;
  const paint = () => {
    context.fillStyle = context.fillStyle === "#000001" ? "#000002" : "#000001";
    context.fillRect(0, 0, 2, 2);
  };
  paint();
  const video = document.createElement("video");
  video.muted = true;
  video.defaultMuted = true;
  video.playsInline = true;
  video.loop = true;
  video.setAttribute("aria-hidden", "true");
  video.style.cssText = "position:fixed;width:1px;height:1px;opacity:0;pointer-events:none";
  video.srcObject = canvas.captureStream(1);
  document.body.appendChild(video);
  video.play().catch(() => {});
  wakeVideo = video;
  wakePaint = setInterval(paint, 500);
  updateWakeButton();
}

function stopFallbackWake() {
  clearInterval(wakePaint);
  wakePaint = 0;
  if (!wakeVideo) return;
  try { wakeVideo.pause(); wakeVideo.srcObject = null; } catch (e) {}
  wakeVideo.remove();
  wakeVideo = null;
}

function onWakeRelease() {
  wakeLock = null;
  updateWakeButton();
  if (wakeWanted && wantsStream()) scheduleWakeRetry();
}

function scheduleWakeRetry() {
  clearTimeout(wakeRetryTimer);
  wakeRetryTimer = setTimeout(() => {
    wakeRetryTimer = 0;
    if (wakeWanted && wantsStream() && document.visibilityState === "visible") requestWakeLock();
  }, 1000);
}

async function requestWakeLock() {
  if (!wakeWanted || wakeLock || document.visibilityState !== "visible") return;
  if (wakeVideo) {
    wakeVideo.play().catch(() => {});
    return;
  }
  if (navigator.wakeLock?.request) {
    try {
      wakeLock = await navigator.wakeLock.request("screen");
      wakeLock.addEventListener("release", onWakeRelease);
      stopFallbackWake();
      updateWakeButton();
      return;
    } catch (e) {}
  }
  startFallbackWake();
}

async function releaseHeldWakeLock() {
  clearTimeout(wakeRetryTimer);
  wakeRetryTimer = 0;
  const held = wakeLock;
  wakeLock = null;
  if (held) {
    try { await held.release(); } catch (e) {}
  }
  stopFallbackWake();
  updateWakeButton();
}

function syncWakeLock() {
  if (wakeWanted && wantsStream()) {
    requestWakeLock();
    clearInterval(wakeWatch);
    wakeWatch = setInterval(() => {
      if (wakeWanted && wantsStream() && !wakeActive()) requestWakeLock();
    }, 20000);
  } else {
    clearInterval(wakeWatch);
    wakeWatch = 0;
    releaseHeldWakeLock();
  }
}

function updateWakeButton() {
  const on = wakeActive();
  els.wakeBtn.setAttribute("aria-pressed", on ? "true" : "false");
  els.wakeBtn.textContent = on ? "Screen stays on" : "Keep screen on";
}

function init() {
  els.host.textContent = location.host;
  wakeWanted = wakePref();
  updateWakeButton();
  updateOutputCanvas();
  updateQuality();
  updateCameraUI();
  updateConnectionUI();

  els.startBtn.addEventListener("click", toggleMicrophone);
  els.muteBtn.addEventListener("click", () => {
    muted = !muted;
    els.muteBtn.textContent = muted ? "Unmute" : "Mute";
    els.micState.textContent = muted ? "Muted" : "Live";
    updateConnectionUI();
  });
  els.wakeBtn.addEventListener("click", async () => {
    wakeWanted = !wakeWanted;
    saveWakePref(wakeWanted);
    syncWakeLock();
  });
  els.cameraBtn.addEventListener("click", () => camera.active ? stopCamera() : startCamera());
  els.cameraResolution.addEventListener("change", updateOutputCanvas);
  els.cameraOrientation.addEventListener("change", updateOutputCanvas);
  els.cameraFps.addEventListener("change", (event) => { camera.fpsLimit = Number(event.target.value); });
  els.cameraQuality.addEventListener("input", updateQuality);
  els.cameraMirror.addEventListener("change", (event) => {
    els.cameraVideo.classList.toggle("mirrored", event.target.checked);
  });

  document.addEventListener("visibilitychange", () => {
    if (document.visibilityState !== "visible") return;
    if ((running || livePending) && audioCtx?.state === "suspended") audioCtx.resume().catch(() => {});
    if (wakeWanted && wantsStream()) requestWakeLock();
    if (wantsStream() && ws?.readyState !== WebSocket.OPEN) retryNow();
  });
  window.addEventListener("online", retryNow);
  window.addEventListener("pagehide", () => {
    stopMicrophone();
    stopCamera();
    releaseHeldWakeLock();
  });

  if (!navigator.mediaDevices?.getUserMedia) {
    showAlert("Browser not supported", "Open the HTTPS page in Safari on iPhone or Chrome on Android.");
  } else if (location.protocol === "http:" && !["localhost", "127.0.0.1"].includes(location.hostname)) {
    showAlert("Insecure connection", "Browsers block microphone and camera access on plain HTTP. Open the HTTPS address shown by Phonemic.");
  }
}

document.addEventListener("DOMContentLoaded", init);
