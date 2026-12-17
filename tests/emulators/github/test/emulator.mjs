// Emulator lifecycle and seed data. The test harness owns these, not Dev Proxy. Each
// test run starts a fresh emulator from the seed below, so runs don't share state.
import { createEmulator } from 'emulate';

export const token = 'emulator-token';
export const owner = 'octocat';
export const repo = 'dev-proxy-emulator-demo';

const seed = {
  tokens: { [token]: { login: owner, scopes: ['repo'] } },
  github: {
    users: [{ login: owner }],
    repos: [{ owner, name: repo }],
  },
};

export async function startGitHubEmulator() {
  // Port 0 lets the OS pick a free port.
  const emulator = await createEmulator({ service: 'github', port: 0, seed });
  return {
    url: emulator.url.replace('//localhost:', '//127.0.0.1:'),
    close: () => emulator.close(),
  };
}

