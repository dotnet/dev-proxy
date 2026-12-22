"""Prints the body of a GET request to the URL in the first argument, using httpx."""
import sys

import httpx

response = httpx.get(sys.argv[1], timeout=30)
response.raise_for_status()
sys.stdout.write(response.text)
