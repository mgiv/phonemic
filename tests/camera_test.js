"use strict";
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const source = fs.readFileSync(path.join(__dirname, "..", "static", "camera.js"), "utf8");
const context = { window: {}, navigator: {} };
context.window.navigator = context.navigator;
context.global = context;
vm.createContext(context);
vm.runInContext(source, context);
const api = context.window.PhoneCam;

assert.equal(api.classifyCamera({ label: "" }, { facingMode: "environment" }), "rear");
assert.equal(api.classifyCamera({ label: "" }, { facingMode: "user" }), "selfie");
assert.equal(api.classifyCamera({ label: "Back Camera" }, {}), "rear");
assert.equal(api.classifyCamera({ label: "Front Camera" }, {}), "selfie");
assert.equal(api.classifyCamera({ label: "Camera 2" }, {}), "unknown");
assert.equal(api.findRearCamera([
  { deviceId: "selfie", label: "Front Camera" },
  { deviceId: "rear", label: "Rear Camera" },
]).deviceId, "rear");

(async () => {
  let requested;
  const rear = { kind: "videoinput", deviceId: "rear", label: "Rear Camera" };
  const selfie = { kind: "videoinput", deviceId: "selfie", label: "Front Camera" };
  context.navigator.mediaDevices = {
    enumerateDevices: async () => [selfie, rear],
    getUserMedia: async (constraints) => {
      requested = constraints;
      return {
        getVideoTracks: () => [{ getSettings: () => ({ deviceId: "rear", facingMode: "environment" }) }],
        getTracks: () => [],
      };
    },
  };
  await api.openRearCamera({ width: 1920, height: 1080 });
  assert.equal(requested.video.deviceId.exact, "rear");

  context.navigator.mediaDevices.enumerateDevices = async () => [
    { kind: "videoinput", deviceId: "generic", label: "" },
  ];
  context.navigator.mediaDevices.getUserMedia = async (constraints) => {
    requested = constraints;
    return {
      getVideoTracks: () => [{ getSettings: () => ({ deviceId: "generic" }) }],
      getTracks: () => [],
    };
  };
  await api.openRearCamera({ width: 1280, height: 720 });
  assert.equal(requested.video.facingMode.exact, "environment");

  context.navigator.mediaDevices.getUserMedia = async () => ({
    getVideoTracks: () => [{ getSettings: () => ({ deviceId: "selfie", facingMode: "user" }) }],
    getTracks: () => [],
  });
  await assert.rejects(() => api.openRearCamera({ width: 1280, height: 720 }), /selfie camera/i);
  console.log("camera tests passed");
})().catch((error) => {
  console.error(error);
  process.exitCode = 1;
});
