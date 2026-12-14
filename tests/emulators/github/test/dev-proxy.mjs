// Dev Proxy lifecycle. Dev Proxy only routes requests and simulates faults; it doesn't
// start or stop the emulator.
import { spawn, execFile } from 'node:child_process';
import { createWriteStream } from 'node:fs';
import { mkdtemp, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { promisify } from 'node:util';

const devproxy = process.env.DEVPROXY || 'devproxy';
const startTimeoutMs = 60_000;
const stopTimeoutMs = 10_000;

export async function startDevProxy({ configFile, env }) {
  // A throwaway root certificate keeps the run from touching the user's Dev Proxy
  // certificate. Clearing DEV_PROXY_API_TOKEN makes Dev Proxy generate a disposable one.
  const workDir = await mkdtemp(join(tmpdir(), 'devproxy-emulator-'));
  const proxyEnv = { ...process.env, ...env, DEV_PROXY_CERT_PATH: join(workDir, 'rootCert.pfx') };
  delete proxyEnv.DEV_PROXY_API_TOKEN;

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
