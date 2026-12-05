// Run after compiling the same .test-build used by npm run test:windows-product.
// Use an interactive Windows session with no other Redlight host. Set REDLIGHT_CLI_PATH
// to the stock CLI and REDLIGHT_PROFILE_DIR to a disposable absolute path, then run
// node test/windows-reconnect.mjs. Quit the isolated host with the same CLI/profile afterward.
import assert from "node:assert/strict";
import childProcess, { execFile, execFileSync } from "node:child_process";
import { syncBuiltinESMExports } from "node:module";
import path from "node:path";
import { setTimeout } from "node:timers/promises";
import { promisify } from "node:util";

assert.equal(process.platform, "win32");
const executable = process.env.REDLIGHT_CLI_PATH;
assert(path.win32.isAbsolute(executable ?? ""), "Set REDLIGHT_CLI_PATH to the stock CLI");
assert(path.win32.isAbsolute(process.env.REDLIGHT_PROFILE_DIR ?? ""), "Use a disposable REDLIGHT_PROFILE_DIR");
const originalSpawn = childProcess.spawn;
const children = [];
let dropReply = false;
let lostReply = "";
childProcess.spawn = (file, args, options) => {
  const child = originalSpawn(file, args, options);
  if (file === executable && args?.[0] === "--stdio") {
    children.push(child);
    const emit = child.stdout.emit;
    child.stdout.emit = function (event, ...parameters) {
      if (event === "data" && dropReply) {
        lostReply += parameters[0].toString();
        if (lostReply.includes("\n")) {
          dropReply = false;
          assert(child.kill(), "Stop only the stdio child this client spawned");
        }
        return true;
      }
      return emit.call(this, event, ...parameters);
    };
  }
  return child;
};
syncBuiltinESMExports();
const { RedlightClient, RedlightError } = await import("../.test-build/redlight/client.js");
const client = new RedlightClient();
const independent = (...args) => JSON.parse(execFileSync(executable, [...args, "--json"], {
  encoding: "utf8", windowsHide: true,
}));
const execute = promisify(execFile);
const independentStatus = async () => {
  const { stdout } = await execute(executable, ["status", "--json"], {
    encoding: "utf8", windowsHide: true, timeout: 8_000,
  });
  return JSON.parse(stdout);
};

async function statusWhileQuitting(read) {
  try {
    return await read;
  } catch (error) {
    let reply;
    try { reply = JSON.parse(error.stderr); }
    catch { throw error; }
    if (reply?.error?.code !== "unreachable" || reply.error.message !== "Redlight is quitting.") throw error;
  }
}

try {
  await client.command(["on"]);
  assert.equal((await client.command(["preset", "warm"])).activePreset, "warm");
  assert.equal((await client.status()).activePreset, "warm");
  assert.equal(children.length, 1);

  dropReply = true;
  await assert.rejects(client.command(["preset", "night"]), RedlightError);
  assert.equal(children.length, 1, "The rejected mutation must not launch a replacement session");
  assert.equal(JSON.parse(lostReply).status.activePreset, "night");
  assert.equal(independent("status").activePreset, "night");
  // An automatic retry would overwrite this independently set baseline.
  assert.equal(independent("preset", "day").activePreset, "day");
  assert.equal((await client.status()).activePreset, "day");
  assert.equal(children.length, 2);
  assert.notEqual(children[0].pid, children[1].pid);

  await setTimeout(500);
  independent("quit");
  const deadline = Date.now() + 8_000;
  for (;;) {
    // Exercise the retiring host with concurrent readers from both CLI entry points.
    const [stdio, separate] = await Promise.all([
      statusWhileQuitting(client.status()), statusWhileQuitting(independentStatus()),
    ]);
    if (stdio?.running === false && separate?.running === false) break;
    assert(Date.now() < deadline, "The host did not finish quitting");
    await setTimeout(5);
  }
  independent("on");
  assert.equal((await client.status()).activePreset, "day");
  assert.equal(children.length, 2);
  assert.equal((await client.command(["preset", "warm"])).activePreset, "warm");
  console.log(JSON.stringify({
    ambiguity: "Actual Night reply discarded after host applied it",
    recoveredBaseline: "day",
    stdioPids: children.map(({ pid }) => pid),
    offlineAfterQuit: true,
    hostRestartKeptClient: true,
    postRestartExplicitCommand: "warm",
  }));
} finally {
  childProcess.spawn = originalSpawn;
  syncBuiltinESMExports();
  client.close();
}
