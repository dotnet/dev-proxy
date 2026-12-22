// Prints the body of a GET request to the URL in the first argument, using Node.js fetch.
const response = await fetch(process.argv[2], { signal: AbortSignal.timeout(30_000) });
if (!response.ok) {
  console.error(`HTTP ${response.status}`);
  process.exit(1);
}
process.stdout.write(await response.text());
