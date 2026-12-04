// Finding an executable on PATH without a shell. On Windows a bare `claude` is `claude.exe` (the
// native installer) or `claude.cmd` (an npm shim). Node cannot spawn a .cmd with shell:false, so
// `.exe` is preferred, and a .cmd shim is read to find the program it launches.
import { accessSync, constants, existsSync, readFileSync, statSync } from "node:fs";
import { delimiter, dirname, isAbsolute, join, resolve as resolvePath } from "node:path";
import type { Env } from "./scrub.js";

function pathDirs(env: Env, platform: NodeJS.Platform): string[] {
  const key = Object.keys(env).find((k) => (platform === "win32" ? k.toUpperCase() === "PATH" : k === "PATH"));
  const value = key === undefined ? undefined : env[key];
  return (value ?? "").split(platform === "win32" ? ";" : delimiter).filter((d) => d.length > 0);
}

function isFile(path: string, platform: NodeJS.Platform): boolean {
  try {
    if (!statSync(path).isFile()) return false;
    if (platform !== "win32") accessSync(path, constants.X_OK);
    return true;
  } catch {
    return false;
  }
}

const NATIVE_EXTS = [".exe", ".com"];
const SHIM_EXTS = [".cmd", ".bat"];

/** The full path of `name`, or undefined. `name` may already be a path. */
export function resolveExecutable(
  name: string,
  env: Env,
  platform: NodeJS.Platform = process.platform,
): string | undefined {
  const hasDir = name.includes("/") || name.includes("\\");
  const candidatesIn = (dir: string, exts: readonly string[]): string[] => {
    const base = hasDir ? resolvePath(name) : join(dir, name);
    if (platform !== "win32") return [base];
    const hasExt = /\.[A-Za-z0-9]+$/.test(name);
    return hasExt ? [base] : exts.map((e) => base + e);
  };
  const dirs = hasDir ? [""] : pathDirs(env, platform);
  const passes = platform === "win32" ? [NATIVE_EXTS, SHIM_EXTS] : [[""]];
  for (const exts of passes) {
    for (const dir of dirs) {
      for (const candidate of candidatesIn(dir, exts)) {
        if (isFile(candidate, platform)) return candidate;
      }
    }
  }
  if (platform === "win32" && hasDir && isAbsolute(name) && existsSync(name)) return name;
  return undefined;
}

export interface Launcher {
  command: string;
  prefixArgs: string[];
}

/**
 * How to start a resolved executable with shell:false. A real executable runs as is. An npm .cmd
 * shim is read for the program it starts: a .js file runs under `node`, an .exe runs directly.
 */
export function launcherFor(path: string, env: Env, platform: NodeJS.Platform = process.platform): Launcher {
  if (platform !== "win32" || !/\.(cmd|bat)$/i.test(path)) return { command: path, prefixArgs: [] };
  const text = readFileSync(path, "utf8");
  const match = /"%dp0%\\([^"]+\.(?:js|mjs|cjs|exe))"/i.exec(text) ?? /"%~dp0\\([^"]+\.(?:js|mjs|cjs|exe))"/i.exec(text);
  const target = match?.[1] === undefined ? undefined : join(dirname(path), ...match[1].split("\\"));
  if (target === undefined || !existsSync(target)) {
    throw new Error(
      `${path} is a .cmd shim that cannot be started without a shell; set NIGHTSHIFT_CLAUDE_BIN to the real claude.exe`,
    );
  }
  if (/\.exe$/i.test(target)) return { command: target, prefixArgs: [] };
  const node = resolveExecutable("node", env, platform) ?? process.execPath;
  return { command: node, prefixArgs: [target] };
}
