"""Spec live-dashboard 6.5: the e2e harness's HTTP checks against a scenario's Analytics, as the dashboard reads it.

    python -I tools/e2e_analytics_http.py --base http://127.0.0.1:5301 --realm http://127.0.0.1:8080/realms/rpg-test \
        --user e2e-dashboard --password <test realm password> --checks <scenario>.analytics-http [--timeout 90]

1. Signs in as the dashboard does: Authorization Code + PKCE (S256) at the public client rpg-dashboard, through Keycloak's own
   login form (no password grant: the client has none), and checks the token was issued to rpg-dashboard.
2. Runs the check file, one line each, in order:
     <path> :: <python expression>   GET <base><path> with the token; the expression sees r (the JSON answer), me (the player's
                                     account id, the token's sub), kept (values kept by earlier lines) and keep(name, value)
                                     (keeps a value, returns True). Retried every 2 s until it is true or --timeout passes.
     @wait <seconds>                 waits (e.g. for a value to stop moving).
   Lines starting with # are comments.
Prints one "ok|FAIL <line>" each; exit 0 all pass, 1 any failure or the sign-in failed, 2 bad usage.
The checks are committed scenario files (no user input): evaluated with a few builtins only.
"""

import argparse
import base64
import hashlib
import html
import json
import re
import secrets
import sys
import time
import urllib.error
import urllib.parse
import urllib.request

CLIENT_ID = "rpg-dashboard"
REDIRECT_URI = "http://127.0.0.1:5200/callback"  # one of the client's redirect URIs; never followed


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


def b64url(data: bytes) -> str:
    return base64.urlsafe_b64encode(data).rstrip(b"=").decode()


def jwt_payload(token: str) -> dict:
    part = token.split(".")[1]
    return json.loads(base64.urlsafe_b64decode(part + "=" * (-len(part) % 4)))


class Browser:
    """Just enough of a browser for Keycloak's login form: no redirects followed, cookies kept by hand (Keycloak marks them
    Secure, which urllib's cookie jar never sends over http, though browsers do on 127.0.0.1), as the C# TestBrowser does."""

    def __init__(self):
        self.opener = urllib.request.build_opener(NoRedirect())
        self.cookies: dict[str, str] = {}

    def go(self, url: str, form: dict | None = None):
        """Returns (status, headers, body)."""
        request = urllib.request.Request(url, data=urllib.parse.urlencode(form).encode() if form is not None else None,
                                         method="POST" if form is not None else "GET")
        if self.cookies:
            request.add_header("Cookie", "; ".join(f"{k}={v}" for k, v in self.cookies.items()))
        try:
            with self.opener.open(request, timeout=20) as answer:
                status, headers, body = answer.status, answer.headers, answer.read().decode("utf-8", "replace")
        except urllib.error.HTTPError as error:
            status, headers, body = error.code, error.headers, error.read().decode("utf-8", "replace")
        for cookie in headers.get_all("Set-Cookie") or []:
            name, _, rest = cookie.partition("=")
            value = rest.split(";", 1)[0]
            if "max-age=0" in cookie.lower() or "expires=thu, 01-jan-1970" in cookie.lower():
                self.cookies.pop(name.strip(), None)
            else:
                self.cookies[name.strip()] = value
        return status, headers, body


def form_of(page: str) -> tuple[str, dict]:
    """The login form's action and its own inputs (hidden ones included)."""
    form = re.search(r'<form[^>]*id="kc-form-login"[^>]*>(.*?)</form>', page, re.S) or re.search(r'<form[^>]*>(.*?)</form>', page, re.S)
    if not form:
        raise RuntimeError("no login form on Keycloak's page")
    action = re.search(r'action="([^"]+)"', form.group(0))
    if not action:
        raise RuntimeError("the login form has no action")
    fields = {}
    for tag in re.findall(r"<input[^>]*>", form.group(1)):
        name = re.search(r'name="([^"]*)"', tag)
        if name:
            value = re.search(r'value="([^"]*)"', tag)
            fields[name.group(1)] = html.unescape(value.group(1)) if value else ""
    return html.unescape(action.group(1)), fields


def sign_in(realm: str, user: str, password: str) -> str:
    browser = Browser()
    verifier = b64url(secrets.token_bytes(48))
    state = b64url(secrets.token_bytes(16))
    query = urllib.parse.urlencode({
        "client_id": CLIENT_ID, "response_type": "code", "scope": "openid", "redirect_uri": REDIRECT_URI, "state": state,
        "code_challenge": b64url(hashlib.sha256(verifier.encode()).digest()), "code_challenge_method": "S256",
    })
    auth_url = f"{realm}/protocol/openid-connect/auth?{query}"
    status, _, page = browser.go(auth_url)
    if status != 200:
        raise RuntimeError(f"the authorize endpoint answered {status}")
    action, fields = form_of(page)
    fields.update({"username": user, "password": password})
    status, headers, page = browser.go(urllib.parse.urljoin(auth_url, action), fields)
    if status not in (302, 303):
        error = re.search(r'id="input-error[^"]*"[^>]*>\s*([^<]+)', page) or re.search(r'class="[^"]*alert[^"]*"[^>]*>(.*?)</', page, re.S)
        raise RuntimeError(f"the login form answered {status}" + (f": {html.unescape(error.group(1)).strip()[:200]}" if error else ""))
    location = headers["Location"]
    params = urllib.parse.parse_qs(urllib.parse.urlparse(location).query)
    if params.get("state") != [state] or "code" not in params:
        raise RuntimeError(f"no code for this state in the redirect: {location[:200]}")
    token_request = urllib.request.Request(f"{realm}/protocol/openid-connect/token", method="POST", data=urllib.parse.urlencode({
        "grant_type": "authorization_code", "client_id": CLIENT_ID, "code": params["code"][0], "redirect_uri": REDIRECT_URI,
        "code_verifier": verifier,
    }).encode())
    with urllib.request.urlopen(token_request, timeout=20) as answer:
        token = json.load(answer)["access_token"]
    claims = jwt_payload(token)
    if claims.get("azp") != CLIENT_ID:
        raise RuntimeError(f"the token was issued to {claims.get('azp')}, not {CLIENT_ID}")
    return token


def get(base: str, path: str, token: str):
    request = urllib.request.Request(base + path, headers={"Authorization": f"Bearer {token}", "Accept": "application/json"})
    try:
        with urllib.request.urlopen(request, timeout=10) as answer:
            return answer.status, json.load(answer)
    except urllib.error.HTTPError as error:
        return error.code, None
    except (urllib.error.URLError, OSError) as error:
        return 0, str(error)


SAFE_BUILTINS = {"len": len, "any": any, "all": all, "sorted": sorted, "set": set, "sum": sum, "min": min, "max": max,
                 "True": True, "False": False, "None": None}


def main() -> int:
    parser = argparse.ArgumentParser()
    for name in ("--base", "--realm", "--user", "--password", "--checks"):
        parser.add_argument(name, required=True)
    parser.add_argument("--timeout", type=float, default=90)
    args = parser.parse_args()
    try:
        token = sign_in(args.realm.rstrip("/"), args.user, args.password)
    except Exception as error:  # noqa: BLE001 - reported, then the run fails
        print(f"FAIL sign-in at {CLIENT_ID} (PKCE): {error}")
        return 1
    me = jwt_payload(token)["sub"]
    print(f"ok   signed in at {CLIENT_ID} with PKCE as {args.user} ({me}), roles {jwt_payload(token).get('roles')}")
    kept: dict = {}

    def keep(name, value):
        kept[name] = value
        return True

    failures = 0
    with open(args.checks, encoding="utf-8") as checks:
        lines = [line.rstrip("\r\n") for line in checks]
    for line in lines:
        if not line.strip() or line.lstrip().startswith("#"):
            continue
        if line.startswith("@wait "):
            time.sleep(float(line.split()[1]))
            continue
        path, _, expression = line.partition(" :: ")
        if not path.startswith("/api/v1/analytics/") or not expression:
            print(f"FAIL bad line (want '<path under /api/v1/analytics/> :: <expression>'): {line}")
            failures += 1
            continue
        deadline = time.monotonic() + args.timeout
        detail = ""
        while True:
            status, body = get(args.base, path, token)
            if status == 200:
                try:
                    # The names are globals, so generator expressions in a line see them too.
                    scope = {"__builtins__": SAFE_BUILTINS, "r": body, "me": me, "kept": kept, "keep": keep}
                    if eval(expression, scope):  # noqa: S307
                        print(f"ok   {line}")
                        break
                    detail = "false"
                except Exception as error:  # noqa: BLE001
                    detail = f"{type(error).__name__}: {error}"
            else:
                detail = f"HTTP {status}"
            if time.monotonic() >= deadline:
                print(f"FAIL {line} ({detail}; last answer {json.dumps(body)[:300]})")
                failures += 1
                break
            time.sleep(2)
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
