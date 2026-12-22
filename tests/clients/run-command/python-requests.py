"""Prints the body of a GET request to the URL in the first argument, using requests."""
import sys

import requests

response = requests.get(sys.argv[1], timeout=30)
response.raise_for_status()
sys.stdout.write(response.text)
