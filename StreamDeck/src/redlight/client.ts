import { spawn } from "node:child_process";
import { access, constants, stat } from "node:fs/promises";
import os from "node:os";
import path from "node:path";
import type { Status } from "./types.js";

export class RedlightError extends Error {
  readonly exitCode?: number;
  readonly stderr?: string;

  constructor(message: string, options: { exitCode?: number; stderr?: string } = {}) {
    super(message);
    this.name = "RedlightError";
    this.exitCode = options.exitCode;
    this.stderr = options.stderr;
  }
}

export type RedlightClientOptions = {
  executablePath?: string;
  environment?: NodeJS.ProcessEnv;
  timeoutMs?: number;
  platform?: NodeJS.Platform;
};

const defaultTimeoutMs = 8_000;

export class RedlightClient {
  private readonly executablePath?: string;
  private readonly environment: NodeJS.ProcessEnv;
  private readonly timeoutMs: number;
  private readonly platform: NodeJS.Platform;

  constructor(options: RedlightClientOptions = {}) {
    this.executablePath = options.executablePath;
    this.environment = { ...process.env, ...options.environment };
    this.timeoutMs = options.timeoutMs ?? defaultTimeoutMs;
    this.platform = options.platform ?? process.platform;
  }

  async command(args: string[]): Promise<Status> {
    return this.run([...args, "--json"]);
  }

  async status(): Promise<Status> {
    return this.run(["status", "--json"]);
  }

  async resolveExecutable(): Promise<string> {
    if (this.executablePath) {
      if (await isExecutable(this.executablePath, this.platform)) return this.executablePath;
      throw new RedlightError(`Configured Redlight executable is not executable: ${this.executablePath}`);
    }

    for (const candidate of executableCandidates(this.platform, this.environment, os.homedir())) {
      if (await isExecutable(candidate, this.platform)) return candidate;
    }

    const install = this.platform === "win32" ? "Install the Redlight Windows CLI" : "Install Redlight";
    throw new RedlightError(`Redlight CLI was not found. ${install} or configure REDLIGHT_CLI_PATH.`);
  }

  private async run(args: string[]): Promise<Status> {
    const executable = await this.resolveExecutable();

    return new Promise<Status>((resolve, reject) => {
      const child = spawn(executable, args, {
        cwd: (this.platform === "win32" ? path.win32 : path).dirname(executable),
        windowsHide: true,
        env: this.environment,
        stdio: ["ignore", "pipe", "pipe"],
      });
      let stdout = "";
      let stderr = "";
      let settled = false;
      const timeout = setTimeout(() => {
        child.kill("SIGKILL");
        finishReject(new RedlightError("Redlight command timed out."));
      }, this.timeoutMs);

      const finishReject = (error: Error) => {
        if (settled) return;
        settled = true;
        clearTimeout(timeout);
        reject(error);
      };
      const finishResolve = (value: Status) => {
        if (settled) return;
        settled = true;
        clearTimeout(timeout);
        resolve(value);
      };

      child.stdout.setEncoding("utf8");
      child.stderr.setEncoding("utf8");
      child.stdout.on("data", (chunk: string) => { stdout += chunk; });
      child.stderr.on("data", (chunk: string) => { stderr += chunk; });
      child.on("error", (error) => finishReject(new RedlightError(error.message)));
      child.on("close", (code) => {
        if (code !== 0) {
          let message = stderr.trim() || `Redlight command failed with exit code ${code ?? "unknown"}.`;
          try {
            const parsed = JSON.parse(stderr) as { error?: { message?: string } };
            message = parsed.error?.message ?? message;
          } catch {
            // Keep the plain-text CLI error.
          }
          finishReject(new RedlightError(message, { exitCode: code ?? undefined, stderr }));
          return;
        }

        try {
          const status = JSON.parse(stdout) as Status;
          if (typeof status.running !== "boolean") {
            throw new Error("Redlight returned a status without a running field.");
          }
          finishResolve(status);
        } catch (error) {
          finishReject(new RedlightError(`Redlight returned invalid JSON status: ${String(error)}`));
        }
      });
    });
  }
}

export function executableCandidates(
  platform: NodeJS.Platform,
  environment: NodeJS.ProcessEnv,
  home: string,
): string[] {
  if (platform === "win32") {
    const variables = new Map(Object.entries(environment).map(([key, value]) => [key.toUpperCase(), value]));
    const localAppData = variables.get("LOCALAPPDATA") || path.win32.join(home, "AppData", "Local");
    return [
      variables.get("REDLIGHT_CLI_PATH"),
      path.win32.join(localAppData, "Programs", "Redlight", "redlight.exe"),
    ].filter((candidate): candidate is string => Boolean(candidate));
  }

  return [
    environment.REDLIGHT_CLI_PATH,
    "/opt/homebrew/bin/redlight",
    "/usr/local/bin/redlight",
    "/Applications/Redlight.app/Contents/MacOS/Redlight",
    path.posix.join(home, "Applications/Redlight.app/Contents/MacOS/Redlight"),
  ].filter((candidate): candidate is string => Boolean(candidate));
}

async function isExecutable(candidate: string, platform: NodeJS.Platform): Promise<boolean> {
  if (platform === "win32") {
    const { root, ext } = path.win32.parse(candidate);
    if (!path.win32.isAbsolute(candidate) || root.length < 2 || ext.toLowerCase() !== ".exe") return false;
  }

  try {
    if (platform !== "win32") await access(candidate, constants.X_OK);
    return (await stat(candidate)).isFile();
  } catch {
    return false;
  }
}
