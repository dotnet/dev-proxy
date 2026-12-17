// Global setup for `node --test`: starts the emulator and Dev Proxy before any test file
// runs and stops both afterwards, including when tests fail. Test files run in child
// processes that inherit the environment variables set here.
import { fileURLToPath } from 'node:url';
import { startGitHubEmulator } from './emulator.mjs';
import { startDevProxy } from './dev-proxy.mjs';

const configFile = fileURLToPath(new URL('../.devproxy/devproxyrc.json', import.meta.url));

let emulator;
let devProxy;

export async function globalSetup() {
  emulator = await startGitHubEmulator();
  try {
    // RewritePlugin reads the emulator URL from this variable.
    devProxy = await startDevProxy({ configFile, env: { GITHUB_EMULATOR_URL: emulator.url } });
  } catch (err) {
    await emulator.close();
    throw err;
  }

  Object.assign(process.env, {
    GITHUB_EMULATOR_URL: emulator.url,
    DEV_PROXY_LOG_FILE: devProxy.logFile,
    // Node.js 24+ built-in fetch uses HTTPS_PROXY when NODE_USE_ENV_PROXY is set. Set
    // both casings because inherited lowercase variables take precedence.
    NODE_USE_ENV_PROXY: '1',
    HTTPS_PROXY: devProxy.proxyUrl,
    https_proxy: devProxy.proxyUrl,
    NO_PROXY: '127.0.0.1,localhost',
    no_proxy: '127.0.0.1,localhost',
    NODE_EXTRA_CA_CERTS: devProxy.caFile,
  });
}

export async function globalTeardown() {
  try {
    await devProxy?.stop();
  } finally {
    await emulator?.close();
  }
}
