"""Container healthcheck: GET /ping."""

import sys
import urllib.error
import urllib.request

request = urllib.request.Request("http://127.0.0.1:8080/ping")

try:
    with urllib.request.urlopen(request, timeout=3) as response:
        sys.exit(0 if response.status == 200 else 1)
except (urllib.error.URLError, OSError):
    sys.exit(1)
