// Dev Proxy lifecycle. Dev Proxy only routes requests and simulates faults; it doesn't
// start or stop the emulator.
import { spawn, execFile } from 'node:child_process';
import { createWriteStream } from 'node:fs';
import { mkdir, mkdtemp, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { isAbsolute, join, resolve } from 'node:path';
import { promisify } from 'node:util';

// Resolve paths against the current folder because Dev Proxy runs in a temp folder. Keep
// bare command names, like the default, for PATH lookup.
const devproxyCommand = process.env.DEVPROXY || 'devproxy';
const devproxy = isAbsolute(devproxyCommand) || !/[\\/]/.test(devproxyCommand)
  ? devproxyCommand
  : resolve(devproxyCommand);
const startTimeoutMs = 60_000;
const stopTimeoutMs = 10_000;

export async function startDevProxy({ configFile, env }) {
  // Run Dev Proxy with a temp home folder and a throwaway root certificate, so it doesn't
  // read or change the user's Dev Proxy state, certificates, or certificate cache. On
  // Windows, Dev Proxy keeps the certificate cache next to its executable, so creating
  // the throwaway root clears that cache; Dev Proxy recreates it as needed.
  // Clearing DEV_PROXY_API_TOKEN makes Dev Proxy generate a disposable API token.
  const workDir = await mkdtemp(join(tmpdir(), 'devproxy-emulator-'));
  const home = join(workDir, 'home');
  const proxyEnv = {
    ...process.env,
    ...env,
    HOME: home,
    USERPROFILE: home,
    XDG_CONFIG_HOME: join(home, '.config'),
    APPDATA: join(home, 'AppData', 'Roaming'),
    LOCALAPPDATA: join(home, 'AppData', 'Local'),
    DEV_PROXY_CERT_PATH: join(workDir, 'rootCert.pfx'),
  };
  delete proxyEnv.DEV_PROXY_API_TOKEN;
  for (const dir of [proxyEnv.XDG_CONFIG_HOME, proxyEnv.APPDATA, proxyEnv.LOCALAPPDATA]) {
    await mkdir(dir, { recursive: true });
  }

  const child = spawn(devproxy, [
    '--config-file', configFile,
    '--as-system-proxy', 'false',
    '--install-cert', 'false',
    '--port', '0',
    '--api-port', '0',
  ], { cwd: workDir, env: proxyEnv, stdio: ['ignore', 'pipe', 'pipe'] });

  // Last resort if the test runner exits without running the global teardown.
  const killOnExit = () => child.kill();
  process.once('exit', killOnExit);

  // Tests read Dev Proxy's output from this file to check messages it only logs.
  const logFile = join(workDir, 'devproxy.log');
  const log = createWriteStream(logFile);
  let output = '';
  const exited = new Promise(resolve => child.once('exit', resolve));
  const stop = async () => {
    process.removeListener('exit', killOnExit);
    if (child.exitCode === null && child.signalCode === null) {
      // On Windows, Node can't send SIGINT and terminates the process instead.
      child.kill('SIGINT');
      const timer = setTimeout(() => child.kill('SIGKILL'), stopTimeoutMs);
      await exited;
      clearTimeout(timer);
    }
    await new Promise(resolve => log.end(resolve));
    await rm(workDir, { recursive: true, force: true });
  };

  try {
    const proxyUrl = await new Promise((resolve, reject) => {
      const timer = setTimeout(() => reject(new Error('Timed out waiting for Dev Proxy to start')), startTimeoutMs);
      const onData = chunk => {
        output += chunk;
        log.write(chunk);
        const match = /Dev Proxy listening on ([\d.]+):(\d+)/.exec(output);
        if (match) {
          clearTimeout(timer);
          resolve(`http://${match[1]}:${match[2]}`);
        }
      };
      child.stdout.setEncoding('utf8').on('data', onData);
      child.stderr.setEncoding('utf8').on('data', onData);
      child.once('error', err => { clearTimeout(timer); reject(err); });
      child.once('exit', code => { clearTimeout(timer); reject(new Error(`Dev Proxy exited with code ${code}`)); });
    });

    // Clients trust Dev Proxy's root certificate explicitly instead of the OS trust store.
    const caFile = join(workDir, 'dev-proxy-ca.pem');
    await promisify(execFile)(devproxy, ['cert', 'export', '--file', caFile], { env: proxyEnv });

    return { proxyUrl, caFile, logFile, stop };
  } catch (err) {
    await stop();
    throw new Error(`${err.message}\n${output}`, { cause: err });
  }
}
