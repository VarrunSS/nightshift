import { ChildProcess, spawn, spawnSync } from 'node:child_process';
import path from 'node:path';
import { createInterface } from 'node:readline';

const HOST_START_LIMIT_MS = 240_000;

/**
 * Starts the E2E host (the real Api on a throwaway Postgres, serving dashboard/dist) and hands its address, the generated
 * token and the control address to the tests through the environment. The host stops when its standard input closes.
 */
export default async function globalSetup(): Promise<() => Promise<void>> {
  const repo = path.resolve(__dirname, '..', '..');
  const pages = path.resolve(__dirname, '..', 'dist', 'dashboard', 'browser');
  const host: ChildProcess = spawn(
    'dotnet',
    ['run', '--project', path.join(repo, 'tests', 'Nightshift.E2eHost'), '--', '--pages', pages],
    { cwd: repo, stdio: ['pipe', 'pipe', 'inherit'] },
  );

  const ready = await new Promise<{ url: string; token: string; control: string }>((resolve, reject) => {
    const timer = setTimeout(() => reject(new Error('the E2E host did not become ready in time')), HOST_START_LIMIT_MS);
    host.once('exit', (code) => reject(new Error(`the E2E host exited early (code ${code})`)));
    const lines = createInterface({ input: host.stdout! });
    lines.on('line', (line) => {
      if (line.startsWith('READY ')) {
        clearTimeout(timer);
        resolve(JSON.parse(line.slice('READY '.length)));
      } else {
        console.log(`[host] ${line}`);
      }
    });
  });

  process.env['E2E_URL'] = ready.url;
  process.env['E2E_TOKEN'] = ready.token;
  process.env['E2E_CONTROL'] = ready.control;

  return async () => {
    host.removeAllListeners('exit');
    host.stdin!.end();
    const exited = new Promise<void>((resolve) => host.once('exit', () => resolve()));
    const timeout = new Promise<void>((resolve) => setTimeout(resolve, 30_000));
    await Promise.race([exited, timeout]);
    if (host.exitCode === null && host.pid) {
      if (process.platform === 'win32') {
        spawnSync('taskkill', ['/PID', String(host.pid), '/T', '/F']);
      } else {
        host.kill('SIGKILL');
      }
    }
  };
}
