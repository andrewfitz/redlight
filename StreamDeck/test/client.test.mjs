import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { once } from "node:events";
import { copyFile, mkdir, mkdtemp, realpath, rm, symlink, writeFile } from "node:fs/promises";
import os from "node:os";
import path from "node:path";
import test from "node:test";
import { executableCandidates, RedlightClient, RedlightError, StdioTransport } from "../.test-build/redlight/client.js";

test("Windows CLI discovery honors the override and uses the per-user Programs directory", () => {
  assert.deepEqual(
    executableCandidates("win32", {
      Redlight_Cli_Path: String.raw`D:\My Tools\Redlight\Redlight.EXE`,
      LocalAppData: String.raw`C:\Users\A B\AppData\Local`,
    }, String.raw`C:\Users\A B`),
    [
      String.raw`D:\My Tools\Redlight\Redlight.EXE`,
      String.raw`C:\Users\A B\AppData\Local\Programs\Redlight\redlight.exe`,
    ],
  );
  assert.deepEqual(
    executableCandidates("win32", {}, String.raw`C:\Users\A B`),
    [String.raw`C:\Users\A B\AppData\Local\Programs\Redlight\redlight.exe`],
  );
});

test("Mac CLI discovery keeps the override and original search order", () => {
  const home = "/Users/A B";
  assert.deepEqual(
    executableCandidates("darwin", { REDLIGHT_CLI_PATH: "/tmp/Redlight CLI" }, home),
    [
      "/tmp/Redlight CLI",
      "/opt/homebrew/bin/redlight",
      "/usr/local/bin/redlight",
      "/Applications/Redlight.app/Contents/MacOS/Redlight",
      "/Users/A B/Applications/Redlight.app/Contents/MacOS/Redlight",
    ],
  );
});

test("Windows rejects relative executable paths and shell scripts", async () => {
  for (const executablePath of ["redlight.exe", String.raw`C:redlight.exe`, String.raw`\redlight.exe`, String.raw`C:\redlight.cmd`]) {
    await assert.rejects(
      new RedlightClient({ platform: "win32", executablePath }).resolveExecutable(),
      RedlightError,
    );
  }
});

async function cliFixture(t) {
  const root = await mkdtemp(path.join(os.tmpdir(), "Redlight CLI "));
  t.after(() => rm(root, { recursive: true, force: true, maxRetries: 3 }));
  const install = path.join(root, "Programs", "Redlight");
  await mkdir(install, { recursive: true });
  const executable = path.join(install, process.platform === "win32" ? "redlight.exe" : "redlight");
  if (process.platform === "win32") await copyFile(process.execPath, executable);
  else await symlink(process.execPath, executable);
  const success = `
    const [script, ...args] = process.argv.slice(1);
    args.unshift(require("node:path").basename(script));
    process.stdout.write(JSON.stringify({ running: true, args, cwd: process.cwd() }));
  `;
  await Promise.all([
    writeFile(path.join(install, "preset"), success),
    writeFile(path.join(install, "status"), success),
    writeFile(path.join(install, "error"), `
      process.exitCode = 2;
      process.stderr.write(JSON.stringify({ error: { message: "display unavailable" } }));
    `),
    writeFile(path.join(install, "wait"), "setInterval(() => {}, 1000);"),
  ]);
  return { install, executable, environment: { LOCALAPPDATA: root } };
}

test("One-shot CLI launches from its install directory and preserves arguments containing spaces", async (t) => {
  const { install, executable, environment } = await cliFixture(t);
  const client = new RedlightClient({ platform: "darwin", environment: { ...environment, REDLIGHT_CLI_PATH: executable } });
  const result = await client.command(["preset", "Warm room"]);
  assert.deepEqual(result.args, ["preset", "Warm room", "--json"]);
  assert.equal(await realpath(result.cwd), await realpath(install));
  assert.deepEqual((await client.status()).args, ["status", "--json"]);
});

test("Windows resolves the per-user CLI when the configured override is a directory", {
  skip: process.platform !== "win32",
}, async (t) => {
  const { install, executable, environment } = await cliFixture(t);
  const invalidOverride = path.join(install, "invalid.exe");
  await mkdir(invalidOverride);
  const client = new RedlightClient({ environment: { ...environment, REDLIGHT_CLI_PATH: invalidOverride } });
  assert.equal(await client.resolveExecutable(), executable);
});

test("One-shot CLI surfaces structured errors and times out a running process", async (t) => {
  const { executable, environment } = await cliFixture(t);
  const client = new RedlightClient({ platform: "darwin", executablePath: executable, environment });
  await assert.rejects(client.command(["error"]), { name: "RedlightError", message: "display unavailable", exitCode: 2 });
  const short = new RedlightClient({ platform: "darwin", executablePath: executable, environment, timeoutMs: 150 });
  await assert.rejects(short.command(["wait"]), { name: "RedlightError", message: "Redlight command timed out." });
});

const stdioFixture = `
  const { createInterface } = require("node:readline");
  createInterface({ input: process.stdin }).on("line", (line) => {
    const args = JSON.parse(line);
    if (args[0] === "wait") return;
    if (args[0] === "quit") process.exit(3);
    const diagnostic = { v: 9, ok: false, error: { code: "invalidInput", message: "unknown preset" } };
    const reply = args[0] === "error" ? { exitCode: 1, diagnostic } :
      { status: { running: true, pid: process.pid, args } };
    process.stdout.write(JSON.stringify(reply) + "\\n");
  });
  process.send("ready");
`;

test("Persistent CLI serializes concurrent requests and recovers without retrying mutations", async (t) => {
  let launches = 0;
  const transport = new StdioTransport(async () => {
    launches += 1;
    const child = spawn(process.execPath, ["-e", stdioFixture], {
      stdio: ["pipe", "pipe", "pipe", "ipc"],
      windowsHide: true,
    });
    try {
      // Time the transport request after the interpreter has installed its reader.
      const [message] = await once(child, "message", { signal: AbortSignal.timeout(8_000) });
      assert.equal(message, "ready");
      return child;
    } catch (error) {
      child.kill();
      throw error;
    }
  }, 750);
  t.after(() => transport.close());

  const [status, preset] = await Promise.all([transport.send(["status"]), transport.send(["preset", "Warm room"])]);
  assert.equal(status.pid, preset.pid);
  assert.deepEqual(preset.args, ["preset", "Warm room"]);
  await assert.rejects(transport.send(["error"]), (error) => {
    assert(error instanceof RedlightError);
    assert.equal(error.exitCode, 1);
    assert.equal(JSON.parse(error.stderr).error.code, "invalidInput");
    return true;
  });
  assert.equal((await transport.send(["status"])).pid, status.pid);
  assert.equal(launches, 1);

  await assert.rejects(transport.send(["quit"]), { exitCode: 3 });
  assert.equal(launches, 1);
  assert.notEqual((await transport.send(["status"])).pid, status.pid);
  await assert.rejects(transport.send(["wait"]), { message: "Redlight command timed out." });
  assert.equal(launches, 2);
  assert.equal((await transport.send(["status"])).running, true);
  assert.equal(launches, 3);
});
