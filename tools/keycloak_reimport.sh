#!/usr/bin/env bash
# Spec player-auth 3.5: reloads realm files into the local Keycloak. --import-realm keeps a realm that already exists, so a
# changed infra/keycloak/realms/<realm>.json needs this: the named realms are deleted (WITH THEIR ACCOUNTS: local dev only)
# and Keycloak restarts, importing them again.
#   tools/keycloak_reimport.sh [realm ...]     (default: rpg rpg-test)
#   tools/keycloak_reimport.sh --add-missing [realm ...]
#     keeps the realms and their accounts: Keycloak's partial import adds the realm roles, clients and service-account users
#     of the files that the realm lacks, and skips every one it has (a changed client is NOT updated: reimport for that).
#     Spec economy-split E11 added rpg-verifier and runs-internal this way.
#   tools/keycloak_reimport.sh --settings [realm ...]
#     keeps the realms and everything in them: the realm file's top-level plain settings (strings, numbers, booleans, such
#     as loginTheme and displayName) and smtpServer are compared with the running realm, and only those that differ are
#     sent (admin API PUT), each change printed ("rpg: displayName RPG -> rpgDemo"). An smtpServer entry that holds an
#     env placeholder (${KC_SMTP_HOST:mailpit}) keeps the running value: Keycloak resolved it at import from its own env.
#     Accounts, clients, flows and roles are untouched. Spec keycloak-theme K9 turned the login theme on this way.
# Reads the admin login from infra/.env (KEYCLOAK_ADMIN, KEYCLOAK_ADMIN_PASSWORD); never prints it.
set -euo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
compose=(docker compose -f "$root/infra/docker-compose.yml")
base=http://127.0.0.1:8080
[[ -f $root/infra/.env ]] || { echo "keycloak_reimport.sh: no infra/.env (copy infra/.env.example)"; exit 1; }
{ _xtrace=$-; set +x; } 2> /dev/null; set -a; source <(tr -d '\r' < "$root/infra/.env"); set +a; [[ $_xtrace == *x* ]] && set -x   # never traced: infra/.env holds secrets
add_missing=0
settings=0
[[ ${1:-} == --add-missing ]] && { add_missing=1; shift; }
[[ ${1:-} == --settings ]] && { settings=1; shift; }
(( $# )) && realms=("$@") || realms=(rpg rpg-test)

# printf, not <<<: --data-urlencode name@- keeps a trailing newline.
token=$(printf '%s' "$KEYCLOAK_ADMIN_PASSWORD" | curl -sf "$base/realms/master/protocol/openid-connect/token" \
	-d grant_type=password -d client_id=admin-cli --data-urlencode "username=$KEYCLOAK_ADMIN" --data-urlencode "password@-" \
	| python -c "import sys, json; print(json.load(sys.stdin)['access_token'])") \
	|| { echo "keycloak_reimport.sh: cannot sign in to the admin API on $base (is Keycloak up?)"; exit 1; }

if (( add_missing )); then
	for realm in "${realms[@]}"; do
		body=$(python -c "
import json, sys
r = json.load(open(sys.argv[1], encoding='utf-8'))
print(json.dumps({'ifResourceExists': 'SKIP', 'roles': {'realm': r['roles']['realm']}, 'clients': r.get('clients', []),
                  'users': [u for u in r.get('users', []) if u.get('serviceAccountClientId')]}))" "$root/infra/keycloak/realms/$realm.json")
		out=$(curl -sf -X POST -H "Authorization: Bearer $token" -H "Content-Type: application/json" --data-binary "$body" 			"$base/admin/realms/$realm/partialImport") || { echo "keycloak_reimport.sh: the partial import of $realm failed"; exit 1; }
		python -c "
import json, sys
r = json.loads(sys.argv[1])
added = [f\"{x['resourceType'].lower()} {x['resourceName']}\" for x in r.get('results', []) if x.get('action') == 'ADDED']
print(sys.argv[2] + ': ' + (', '.join(added) if added else 'nothing missing'))" "$out" "$realm"
	done
	exit 0
fi

if (( settings )); then
	for realm in "${realms[@]}"; do
		# The token reaches python through its environment, never its arguments (a process list would show those).
		KC_ADMIN_TOKEN=$token PYTHONIOENCODING=utf-8 python -I -c '
import json, os, re, sys, urllib.request
base, realm, path = sys.argv[1], sys.argv[2], sys.argv[3]
headers = {"Authorization": "Bearer " + os.environ["KC_ADMIN_TOKEN"], "Content-Type": "application/json"}
placeholder = re.compile(r"\$\{[^}]*\}")
wanted = json.load(open(path, encoding="utf-8"))
with urllib.request.urlopen(urllib.request.Request(f"{base}/admin/realms/{realm}", headers=headers)) as answer:
    running = json.load(answer)
show = lambda v: json.dumps(v) if not isinstance(v, str) else v
update, changes = {}, []
for key, value in wanted.items():
    if key in ("id", "realm") or isinstance(value, (dict, list)) or value is None:
        continue
    if running.get(key) != value:
        update[key] = value
        changes.append(f"{key} {show(running.get(key))} -> {show(value)}")
smtp = dict(running.get("smtpServer") or {})
for key, value in (wanted.get("smtpServer") or {}).items():
    if isinstance(value, str) and placeholder.search(value):
        continue   # resolved by Keycloak from its own env at import: keep what it holds
    if smtp.get(key) != value:
        changes.append(f"smtpServer.{key} {show(smtp.get(key))} -> {show(value)}")
        smtp[key] = value
if any(c.startswith("smtpServer.") for c in changes):
    update["smtpServer"] = smtp
if not update:
    print(f"{realm}: nothing to change")
    sys.exit(0)
request = urllib.request.Request(f"{base}/admin/realms/{realm}", data=json.dumps(update).encode(), headers=headers, method="PUT")
urllib.request.urlopen(request).close()
for change in changes:
    print(f"{realm}: {change}")
' "$base" "$realm" "$root/infra/keycloak/realms/$realm.json" || { echo "keycloak_reimport.sh: updating the settings of $realm failed"; exit 1; }
	done
	exit 0
fi

for realm in "${realms[@]}"; do
	[[ $realm == master ]] && { echo "keycloak_reimport.sh: refusing to delete master"; exit 1; }
	code=$(curl -s -o /dev/null -w '%{http_code}' -X DELETE -H "Authorization: Bearer $token" "$base/admin/realms/$realm")
	case $code in
		204) echo "deleted realm $realm" ;;
		404) echo "realm $realm did not exist" ;;
		*) echo "keycloak_reimport.sh: deleting $realm answered $code"; exit 1 ;;
	esac
done

echo "restarting keycloak (imports the missing realms)"
"${compose[@]}" restart keycloak > /dev/null
for _ in $(seq 1 180); do
	status=$(docker inspect -f '{{.State.Health.Status}}' rpg-keycloak-1 2> /dev/null | tr -d '\r')
	[[ $status == healthy ]] && { echo "keycloak is ready"; exit 0; }
	sleep 1
done
echo "keycloak_reimport.sh: keycloak is not healthy, see: docker compose logs keycloak"
exit 1
