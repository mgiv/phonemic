(function (global) {
  "use strict";

  const SELFIE = /\b(front|selfie|user|face)\b/i;
  const REAR = /\b(rear|back|environment|world|main)\b/i;

  function classifyCamera(device, settings) {
    const facing = settings && settings.facingMode ? settings.facingMode : device && device.facingMode;
    if (facing === "user") return "selfie";
    if (facing === "environment") return "rear";

    const label = (device && device.label) || "";
    if (SELFIE.test(label)) return "selfie";
    if (REAR.test(label)) return "rear";
    return "unknown";
  }

  function findRearCamera(devices) {
    return devices.find((device) => classifyCamera(device) === "rear") || null;
  }

  async function openRearCamera(size) {
    if (!global.navigator.mediaDevices || !navigator.mediaDevices.getUserMedia) {
      throw new Error("This browser does not expose camera access. Open the HTTPS page in Safari or Chrome.");
    }

    const devices = await navigator.mediaDevices.enumerateDevices().catch(() => []);
    const cameras = devices.filter((device) => device.kind === "videoinput");
    const rear = findRearCamera(cameras);
    let requestedExactEnvironment = false;
    const video = rear
      ? { deviceId: { exact: rear.deviceId } }
      : { facingMode: { exact: "environment" } };
    if (!rear) requestedExactEnvironment = true;
    video.width = { ideal: size.width };
    video.height = { ideal: size.height };
    video.frameRate = { ideal: 30, max: 30 };

    let stream;
    try {
      stream = await navigator.mediaDevices.getUserMedia({ audio: false, video });
    } catch (error) {
      if (error && (error.name === "OverconstrainedError" || error.name === "NotFoundError")) {
        throw new Error("No rear camera was found. Phonemic will not open the selfie camera.");
      }
      if (error && (error.name === "NotAllowedError" || error.name === "SecurityError")) {
        throw new Error("Camera permission was denied. Allow camera access for this site and try again.");
      }
      if (error && error.name === "NotReadableError") {
        throw new Error("The rear camera is busy in another app. Close that app and try again.");
      }
      throw error;
    }

    const track = stream.getVideoTracks()[0];
    const settings = track ? track.getSettings() : {};
    const deviceId = settings.deviceId || (rear && rear.deviceId) || "";
    const labeledDevices = await navigator.mediaDevices.enumerateDevices().catch(() => cameras);
    const selected = labeledDevices.find((device) => device.deviceId === deviceId) || rear;
    const kind = classifyCamera(selected, settings);
    if (kind !== "rear" && !(kind === "unknown" && requestedExactEnvironment)) {
      stream.getTracks().forEach((track) => track.stop());
      throw new Error(kind === "selfie"
        ? "The selfie camera was selected. Phonemic stopped it and will only use the rear camera."
        : "The browser could not verify the rear camera. Phonemic stopped instead of risking the selfie camera.");
    }

    return stream;
  }

  global.PhoneCam = { classifyCamera, findRearCamera, openRearCamera };
})(window);
