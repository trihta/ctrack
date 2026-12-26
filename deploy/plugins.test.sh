#!/usr/bin/env bash
# Every plugin runs as its plugin.json says and locked in: compares the stack file with the descriptions. Needs docker compose and python3.
# And start-stack.sh, with a stand-in for docker: running plugins get the new version and go on, the others stay stopped.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd); t=$(mktemp -d); trap 'rm -r "${t:?}"' EXIT
fail() { echo "FAILED: $1" >&2; exit 1; }
sed 's/^\([A-Z_]*PASSWORD\|CTRACK_WORKER_CREDENTIAL_KEY\)=$/\1=ci-only/' "$here/.env.example" > "$t/.env"
docker compose --env-file "$t/.env" -f "$here/docker-compose.yml" --profile plugins config --format json > "$t/stack.json"
python3 - "$t/stack.json" "$here/../plugins" <<'P'
import glob, json, os, sys
stack = json.load(open(sys.argv[1])); services = stack["services"]; nets = {n: set(s.get("networks", {})) for n, s in services.items()}
plugins = {os.path.basename(os.path.dirname(f)): json.load(open(f)) for f in glob.glob(sys.argv[2] + "/*/plugin.json")}
assert plugins, "no plugins found"
assert {p["id"] for p in plugins.values()} == set(plugins), "a folder is called like its plugin"
on_server = {i for i, p in plugins.items() if "server" in p["runsOn"]}
assert {n[7:] for n in services if n.startswith("plugin-")} == on_server, "every plugin for the server is in the stack file, and no other"
for i in sorted(on_server):
    p, s, name = plugins[i], services["plugin-" + i], "plugin-" + i
    def must(ok, what): assert ok, f"{name}: {what}"
    must(s.get("profiles") == ["plugins"], "is started only from the console")
    must(s.get("read_only") is True and s.get("cap_drop") == ["ALL"] and "no-new-privileges:true" in s.get("security_opt", []), "is locked in")
    must(s.get("pids_limit") and s.get("mem_limit") and s.get("mem_limit") == s.get("memswap_limit"), "has limits and no swap")
    must(not s.get("ports") and not s.get("privileged") and not s.get("user") and not s.get("cap_add") and not s.get("devices") and s.get("network_mode") is None, "has no way in and no rights")
    must(not s.get("depends_on"), "waits for nothing of Talerino")
    inside, out = f"plug-{i}", f"plug-{i}-out"
    must(nets[name] == ({inside, out} if p["hosts"] else {inside}), "is on its own networks, with a way out only when it names whom it talks to")
    must(stack["networks"][inside].get("internal") is True, "its inner network has no way out")
    must({n for n, x in nets.items() if inside in x} == {name, "api", "worker"} and (not p["hosts"] or {n for n, x in nets.items() if out in x} == {name}), "only the API and the worker reach it")
    own = p.get("storage") is not None
    must(bool(s.get("volumes")) == own and bool(s.get("secrets")) == own, "has storage of its own exactly when its description says why")
    for v in s.get("volumes", []): must(v["type"] == "volume" and [n for n, x in services.items() if any(w.get("source") == v["source"] for w in x.get("volumes", []))] == [name], "nobody else has its storage")
    for k in s.get("secrets", []): must([n for n, x in services.items() if any(w["source"] == k["source"] for w in x.get("secrets", []))] == [name], "nobody else has its key")
    must(not any(w in k.upper() for k in s.get("environment", {}) for w in ("PASSWORD", "KEY", "SECRET", "TOKEN", "CONNECTION")), "has no secret in its settings")
made = open(os.path.join(sys.argv[2], "../deploy/ensure-settings.sh")).read()
for i in on_server:
    if plugins[i].get("storage"): assert i in made.split("for plugin in ")[1].split(";")[0].split(), f"plugin-{i}: ensure-settings.sh makes its key"
print("ok:", ", ".join(sorted(on_server)))
P

mkdir "$t/bin" "$t/stack"; cp "$here/start-stack.sh" "$t/stack/"
cat > "$t/bin/docker" <<'X'
#!/usr/bin/env bash
echo "$*" >> "$LOG"
if [ -n "${BROKEN:-}" ] && [[ "$*" == *"$BROKEN"* ]]; then exit 1; fi
case "$*" in
  *"ps --services"*) printf '%s\n' api $RUNNING ;;
  *"config --services"*) printf '%s\n' api worker $KNOWN ;;
esac
X
chmod +x "$t/bin/docker"; export PATH="$t/bin:$PATH" LOG="$t/log"
run() { : > "$LOG"; env "$@" bash "$t/stack/start-stack.sh" || fail "start-stack.sh"; }
run RUNNING="plugin-a plugin-old" KNOWN="plugin-a plugin-b"
grep -Fxq "compose --profile plugins pull" "$LOG" && grep -Fxq "compose up -d --remove-orphans" "$LOG" || fail "the core"
grep -Fxq "compose --profile plugins up -d --no-start --no-deps plugin-a plugin-b" "$LOG" || fail "all of them are put there: $(cat "$LOG")"
[ "$(grep -c ' start ' "$LOG")" = 1 ] && grep -Fxq "compose --profile plugins start plugin-a" "$LOG" || fail "only what ran is started: $(cat "$LOG")"
for broken in "ps --services" "config --services"; do
  if env BROKEN="$broken" RUNNING=plugin-a KNOWN=plugin-a bash "$t/stack/start-stack.sh" > /dev/null 2>&1; then fail "a good release although Docker failed at: $broken"; fi
done
run RUNNING= KNOWN=; if grep -Eq "no-start| start " "$LOG"; then fail "nothing to do without plugins"; fi
echo ok
