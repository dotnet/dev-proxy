// The app code under test. It calls the real GitHub API URL and knows nothing about
// the emulator or Dev Proxy: routing is configured outside the app.
const apiUrl = 'https://api.github.com';

export function createGitHubClient({ token }) {
  const request = (path, init = {}) =>
    fetch(`${apiUrl}${path}`, {
      ...init,
      headers: {
        accept: 'application/vnd.github+json',
        authorization: `Bearer ${token}`,
        'content-type': 'application/json',
        ...init.headers,
      },
      signal: AbortSignal.timeout(30_000),
    });

  return {
    createIssue: (owner, repo, issue) =>
      request(`/repos/${owner}/${repo}/issues`, { method: 'POST', body: JSON.stringify(issue) }),
    listIssues: (owner, repo) => request(`/repos/${owner}/${repo}/issues`),
  };
}
