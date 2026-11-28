import assert from "node:assert/strict";
import { copyFile, mkdir, mkdtemp, realpath, rm, symlink, writeFile } from "node:fs/promises";
import os from "node:os";
import path from "node:path";
import test from "node:test";
import { executableCandidates, RedlightClient, RedlightError } from "../.test-build/redlight/client.js";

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

test("CLI launches from its install directory and preserves arguments containing spaces", async (t) => {
  const { install, executable, environment } = await cliFixture(t);
  const client = new RedlightClient({ environment: { ...environment, REDLIGHT_CLI_PATH: executable } });
  const result = await client.command(["preset", "Warm room"]);
  assert.deepEqual(result.args, ["preset", "Warm room", "--json"]);
  assert.equal(await realpath(result.cwd), await realpath(install));
  assert.deepEqual((await client.status()).args, ["status", "--json"]);
});

test("Windows launches the per-user CLI when the configured override is a directory", {
  skip: process.platform !== "win32",
}, async (t) => {
  const { install, executable, environment } = await cliFixture(t);
  const invalidOverride = path.join(install, "invalid.exe");
  await mkdir(invalidOverride);
  const client = new RedlightClient({ environment: { ...environment, REDLIGHT_CLI_PATH: invalidOverride } });
  assert.equal(await client.resolveExecutable(), executable);
  assert.deepEqual((await client.status()).args, ["status", "--json"]);
});

test("CLI surfaces structured errors and times out a running process", async (t) => {
  const { executable, environment } = await cliFixture(t);
  const client = new RedlightClient({ executablePath: executable, environment });
  await assert.rejects(client.command(["error"]), { name: "RedlightError", message: "display unavailable", exitCode: 2 });
  const short = new RedlightClient({ executablePath: executable, environment, timeoutMs: 150 });
  await assert.rejects(short.command(["wait"]), { name: "RedlightError", message: "Redlight command timed out." });
});
