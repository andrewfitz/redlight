import assert from "node:assert/strict";
import path from "node:path";
import { performance } from "node:perf_hooks";
import { setTimeout } from "node:timers/promises";
import { setColorUnit } from "../.test-build/actions/action-support.js";
import { AdjustAction } from "../.test-build/actions/adjust.js";
import { PausePeekAction } from "../.test-build/actions/pause-peek.js";
import { PresetAction } from "../.test-build/actions/preset.js";
import { StatusAction } from "../.test-build/actions/status.js";
import { PauseAction, ResumeAction, ToggleAction } from "../.test-build/actions/toggle.js";
import { RedlightError } from "../.test-build/redlight/client.js";
import { createRuntime } from "../.test-build/redlight/runtime.js";

assert.equal(process.platform, "win32", "Run the product smoke test in an interactive Windows session");
const useWarmProfile = process.argv.includes("--restore-warm");
assert(useWarmProfile || path.win32.isAbsolute(process.env.REDLIGHT_PROFILE_DIR ?? ""),
  "Use a fresh, isolated REDLIGHT_PROFILE_DIR or a test profile already set to Warm");

const runtime = createRuntime();
const executable = await runtime.client.resolveExecutable();
const expected = process.env.REDLIGHT_CLI_PATH || path.join(process.env.LOCALAPPDATA, "Programs", "Redlight", "redlight.exe");
assert.equal(executable.toLowerCase(), expected.toLowerCase());
console.log(JSON.stringify({ node: process.version, architecture: process.arch, executable }));

try {
  await smoke();
} finally {
  runtime.client.close();
}

async function smoke() {
  if (process.argv.includes("--offline")) {
    const status = await runtime.client.status();
    assert.equal(status.running, false);
    assert.equal((await runtime.client.command(["peek", "on"])).running, false);
    assert.equal((await runtime.client.status()).running, false);
    console.log("Offline status and passive Peek passed");
    return;
  }

  const initial = await runtime.status.refresh();
  if (useWarmProfile) {
    assert.equal(initial.activePreset, "warm");
    assert.equal(initial.on, true);
    assert(!initial.pausedUntil && !initial.peeking);
  }
  try {
    await verifyActions(initial);
  } finally {
    if (useWarmProfile) {
      await runtime.client.command(["peek", "off"]);
      await runtime.client.command(["resume"]);
      await runtime.client.command(["preset", "warm"]);
      const restored = await runtime.client.command(["on"]);
      assert.equal(restored.activePreset, "warm");
      assert.equal(restored.on, true);
      console.log("Restored Warm");
    }
  }
}

async function verifyActions(initial) {
  assert.equal(initial.running, true, "Start the product host with the same profile before running this test");
  assert.equal(initial.adaptive, false, "Use a fresh product profile for deterministic adjustment assertions");
  assert(typeof initial.version === "string");
  assert(initial.displays.some((display) => display.enabled), "The fresh profile should have an enabled desktop display");

  const key = surface("key");
  const peekKey = surface("peek");
  const statusKey = surface("status-key");
  const statusDial = surface("status-dial", true);
  const dial = surface("dial", true);
  const status = new StatusAction(runtime);
  const peek = new PausePeekAction(runtime);
  const adjust = new AdjustAction(runtime);
  const dialEvent = event(dial, { channel: "color", step: 5 });
  setColorUnit(statusDial.id, "kelvin");
  status.onWillAppear({ action: statusDial });
  status.onWillAppear({ action: statusKey });
  peek.onWillAppear({ action: peekKey });
  try {
    const kelvin = initial.colorKelvin?.target;
    const color = Number.isFinite(kelvin) ? `${Math.round(kelvin)}K` : `${Math.round(initial.color.target)}%`;
    assert.equal(statusDial.feedback.color, `Color temp   ${color}`);
    assert.match(statusKey.svg, /W [0-9]+%/);
    assert.equal(statusDial.feedback.title, "On");

    const toggle = new ToggleAction(runtime);
    await press(toggle, key);
    assert.equal(runtime.status.status.on, false);
    await peek.onKeyDown(event(peekKey));
    assert.equal(peekKey.alerts.length, 1, "An invalid Peek must alert the key");
    assert.match(peekKey.title, /^Error\nTurn Redlight on/);
    peekKey.alerts.length = 0;
    await press(toggle, key);
    assert.equal(runtime.status.status.on, true);
    console.log("Toggle and live key/dial status passed");

    const preset = new PresetAction(runtime);
    for (const name of ["day", "sunset", "night", "late", "warm"]) {
      await press(preset, key, { preset: name });
      const current = runtime.status.status;
      assert.equal(current.activePreset, name === "late" ? "deep-red" : name);
      const definition = current.presets.find((item) => item.id === current.activePreset);
      assert.equal(current.color.set, definition.color);
      assert.equal(current.whitepoint.set, definition.whitepoint);
    }
    console.log("Five preset actions passed");

    adjust.onWillAppear(dialEvent);
    await press(adjust, key, { channel: "whitepoint", direction: "down", step: 7.25 });
    assert.equal(runtime.status.status.whitepoint.set, 73);
    adjust.onDialRotate({ ...dialEvent, payload: { ...dialEvent.payload, ticks: -2 } });
    await until(() => runtime.status.status.color.set === 60, "dial rotation");
    assert.equal(dial.feedback.indicator, runtime.status.status.color.target);
    await adjust.onDialDown(dialEvent);
    assert.equal(runtime.status.status.color.set, 100);
    await adjust.onDialDown(event(dial, { channel: "whitepoint" }));
    assert.equal(runtime.status.status.whitepoint.set, 100);
    assert.deepEqual(dial.alerts, []);
    adjust.onWillDisappear(dialEvent);
    console.log("Button adjustment, dial rotation, and channel resets passed");

    await press(new PauseAction(runtime), key);
    const deadline = runtime.status.status.pausedUntil;
    assert(Date.parse(deadline) > Date.now());
    assert.equal(runtime.status.status.on, false);
    await press(peek, peekKey);
    assert.equal(runtime.status.status.peeking, true);
    // The host's four-second lease must still be active after the initial lease has expired.
    await setTimeout(4_500);
    assert.equal((await runtime.client.status()).peeking, true);
    await peek.onKeyUp({ action: peekKey });
    assert.equal(runtime.status.status.peeking, false);
    assert.equal(runtime.status.status.pausedUntil, deadline);
    await press(new ResumeAction(runtime), key);
    assert(!runtime.status.status.pausedUntil);
    assert.equal(runtime.status.status.on, true);
    assert.deepEqual(peekKey.alerts, []);
    console.log("Pause, held Peek renewal, release, and Resume passed");

    const savedStatus = runtime.status.status;
    await assert.rejects(runtime.execute(["preset", "missing-smoke-preset"]), (error) => {
      assert(error instanceof RedlightError);
      assert(error.exitCode > 0);
      const diagnostic = JSON.parse(error.stderr);
      assert.equal(diagnostic.v, 9);
      assert.equal(diagnostic.ok, false);
      const details = diagnostic.error;
      assert.equal(error.message, details.message);
      assert.equal(details.code, "invalidInput");
      console.log(JSON.stringify({ errorCode: details.code, exitCode: error.exitCode }));
      return true;
    });
    assert.equal(runtime.status.status, savedStatus);

    const started = performance.now();
    await runtime.client.command(["preset", "night"]);
    await until(() => runtime.status.status.activePreset === "night", "out-of-band status poll");
    assert.match(statusKey.svg, />C 25%</);
    const updateMs = performance.now() - started;

    const samples = [];
    for (let index = 0; index < 12; index++) {
      const start = performance.now();
      assert.equal((await runtime.client.status()).running, true);
      samples.push(Math.round(performance.now() - start));
    }
    console.log(JSON.stringify({ statusUpdateMs: Math.round(updateMs), cliStatusMs: samples }));
  } finally {
    adjust.onWillDisappear(dialEvent);
    await peek.onWillDisappear({ action: peekKey });
    status.onWillDisappear({ action: statusDial });
    status.onWillDisappear({ action: statusKey });
    setColorUnit(statusDial.id);
  }
}

function surface(id, dial = false) {
  return {
    id,
    alerts: [],
    device: { id: "smoke" },
    isKey: () => !dial,
    isDial: () => dial,
    async setTitle(title) { this.title = title; },
    async setImage(image) { this.svg = Buffer.from(image.split(",")[1], "base64").toString(); },
    async setFeedback(feedback) { this.feedback = feedback; },
    async showAlert() { this.alerts.push(this.title); },
  };
}

function event(action, settings = {}) {
  return { action, payload: { settings } };
}

async function press(control, action, settings) {
  const alerts = action.alerts.length;
  await control.onKeyDown(event(action, settings));
  assert.equal(action.alerts.length, alerts, action.title);
}

async function until(matches, operation) {
  const deadline = performance.now() + 6_000;
  while (!matches()) {
    assert(performance.now() < deadline, `Timed out waiting for ${operation}`);
    await setTimeout(25);
  }
}
