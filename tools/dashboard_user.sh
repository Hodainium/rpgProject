#!/usr/bin/env bash
# Spec live-dashboard L6 (dev only): gives an existing account in the local Keycloak the dashboard's roles: analytics-reader,
# and ops-admin with --ops (it shows the Flags page). Without --ops an account that holds ops-admin loses it (the roles are
# what the flags say). It never creates an account and never touches a password (user, 2026-12-13):
#   - the account exists: it shows the account and the change, and asks before changing anything (--yes skips the question);
#   - it does not: it opens the realm's sign-in page in the browser, where "Register" makes the account the normal way (the
#     verification email lands in Mailpit, http://127.0.0.1:8025); then run it again.
#   tools/dashboard_user.sh <username or email> [--ops] [--yes] [--realm rpg-test|rpg]    (default realm: rpg-test,
#   the one the local stack trusts in Development; production grants the roles in Keycloak's admin console)
# Exit 0: done or nothing to change; 3: no such account (the page was opened); 4: not confirmed; 1: an error.
# Run it again after a realm reimport (tools/keycloak_reimport.sh deletes the realm's accounts). Reads only the Keycloak admin
# login from infra/.env (KEYCLOAK_ADMIN, KEYCLOAK_ADMIN_PASSWORD); never prints a secret.
set -euo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
base=http://127.0.0.1:8080
usage() { echo "usage: tools/dashboard_user.sh <username or email> [--ops] [--yes] [--realm rpg-test|rpg]" >&2; exit 2; }
user=""; ops=0; yes=0; realm=rpg-test
while (( $# )); do
	case $1 in
		--ops) ops=1; shift ;;
		--yes) yes=1; shift ;;
		--realm) [[ $# -ge 2 ]] || usage; realm=$2; shift 2 ;;
		-*) usage ;;
		*) [[ -z $user ]] || usage; user=$1; shift ;;
	esac
done
[[ -n $user ]] || usage
[[ $realm == rpg || $realm == rpg-test ]] || usage
[[ $user =~ ^[A-Za-z0-9._+@-]{3,254}$ ]] || { echo "dashboard_user.sh: give a username or an email"; exit 2; }
[[ -f $root/infra/.env ]] || { echo "dashboard_user.sh: no infra/.env (copy infra/.env.example)"; exit 1; }
{ _xtrace=$-; set +x; } 2> /dev/null; set -a; source <(tr -d '\r' < "$root/infra/.env"); set +a; [[ $_xtrace == *x* ]] && set -x   # never traced: infra/.env holds secrets

# printf, not <<<: --data-urlencode name@- keeps a trailing newline.
token=$(printf '%s' "$KEYCLOAK_ADMIN_PASSWORD" | curl -sf "$base/realms/master/protocol/openid-connect/token" \
	-d grant_type=password -d client_id=admin-cli --data-urlencode "username=$KEYCLOAK_ADMIN" --data-urlencode "password@-" \
	| python -c "import sys, json; print(json.load(sys.stdin)['access_token'])") \
	|| { echo "dashboard_user.sh: cannot sign in to the admin API on $base (is Keycloak up?)"; exit 1; }

# The token reaches python through its environment, never its arguments (a process list would show those).
status=0
KC_ADMIN_TOKEN=$token PYTHONIOENCODING=utf-8 python -I -c '
import json, os, sys, urllib.parse, urllib.request, webbrowser
base, realm, user, ops, yes = sys.argv[1], sys.argv[2], sys.argv[3], sys.argv[4] == "1", sys.argv[5] == "1"
admin = f"{base}/admin/realms/{realm}"
headers = {"Authorization": "Bearer " + os.environ["KC_ADMIN_TOKEN"], "Content-Type": "application/json"}

def call(method, path, body=None):
    data = None if body is None else json.dumps(body).encode()
    with urllib.request.urlopen(urllib.request.Request(admin + path, data=data, method=method, headers=headers)) as answer:
        text = answer.read()
        return json.loads(text) if text else None

field = "email" if "@" in user else "username"
found = call("GET", f"/users?exact=true&{field}=" + urllib.parse.quote(user))
if not found:
    page = f"{base}/realms/{realm}/account/"
    print(f"{realm}: no account {user}. Opening {page}: choose Register there and make the account the normal way")
    print("(the verification email is in Mailpit, http://127.0.0.1:8025), then run this again.")
    webbrowser.open(page)
    sys.exit(3)

account = found[0]
uid = account["id"]
held = {r["name"] for r in call("GET", f"/users/{uid}/role-mappings/realm")}
wanted = {"analytics-reader"} | ({"ops-admin"} if ops else set())
add = sorted(wanted - held)
remove = ["ops-admin"] if not ops and "ops-admin" in held else []
who = account["username"] + (" <" + account["email"] + ">" if account.get("email") else "")
if not add and not remove:
    print(f"{realm}: {who} already has " + ", ".join(sorted(wanted)) + "; nothing changed")
    sys.exit(0)

print(f"{realm}: found the existing account {who}")
for name in add:
    print(f"  add    {name}")
for name in remove:
    print(f"  remove {name}")
if not yes:
    if not sys.stdin.isatty():
        print("dashboard_user.sh: cannot ask (no terminal); run it in a terminal or pass --yes. Nothing changed")
        sys.exit(4)
    if input("Change the roles of this existing account? [y/N] ").strip().lower() not in ("y", "yes"):
        print("nothing changed")
        sys.exit(4)
if add:
    call("POST", f"/users/{uid}/role-mappings/realm", [call("GET", "/roles/" + name) for name in add])
if remove:
    call("DELETE", f"/users/{uid}/role-mappings/realm", [call("GET", "/roles/" + name) for name in remove])
print(f"{realm}: {who} now has " + ", ".join(sorted(wanted)) + " (sign out of the dashboard and in again to use them)")
' "$base" "$realm" "$user" "$ops" "$yes" || status=$?
case $status in
	0|3|4) exit $status ;;
	*) echo "dashboard_user.sh: the admin API refused a call (see above)"; exit 1 ;;
esac
