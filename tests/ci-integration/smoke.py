import json
from urllib.request import urlopen

with urlopen("https://api.devproxy-ci.invalid/python", timeout=10) as response:
    if response.status != 200 or json.load(response) != {"client": "python-ci-mock"}:
        raise AssertionError("Python did not receive its Dev Proxy mock")
