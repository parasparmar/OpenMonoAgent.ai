#!/usr/bin/env bash
# `openmono receive` and `openmono jobs` (scripts/lib/jobs.sh), with stand-ins for docker
# and tmux: a good package lands in its own private folder and starts; anything else is
# refused and leaves nothing behind.
set -uo pipefail
REPO_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
for c in jq git tar; do command -v "$c" >/dev/null || { echo "skip: $c missing"; echo "pass=0 fail=0"; exit 0; }; done
pass=0; fail=0
check() { if eval "$2"; then echo "ok   - $1"; pass=$((pass + 1)); else echo "FAIL - $1"; fail=$((fail + 1)); fi; }

T="$(mktemp -d)"; trap 'rm -rf "$T"' EXIT
export HOME="$T/home" TMUX_LOG="$T/tmux.log"; unset OPENMONO_JOBS_DIR
mkdir -p "$HOME/.openmono" "$T/bin"
printf '#!/bin/sh\n[ ! -e "%s/no-docker" ]\n' "$T" > "$T/bin/docker"
printf '#!/bin/sh\ncase "$*" in *has-session*) exit 1;; esac\nprintf "%%s\\n" "$*" >> "$TMUX_LOG"\n' > "$T/bin/tmux"
chmod +x "$T/bin/"*; export PATH="$T/bin:$PATH"

# package <id> <project>: a package on stdout
package() {
    local p="$T/pkg"; rm -rf "$p"; mkdir -p "$p/files" "$p/sessions" "$p/artifacts/tool-log"
    git -C "$p/files" init -q; echo work > "$p/files/a.txt"; echo out > "$p/artifacts/tool-log/1.txt"
    echo '{}' > "$p/sessions/2026-01-01_$1.jsonl"; echo '[]' > "$p/sessions/2026-01-01_$1.checkpoints.json"
    jq -n --arg i "$1" --arg p "$2" '{version:1,session_id:$i,project:$p,source_dir:"C:\\Work\\It'"'"'s $(x)",autocrlf:"true"}' > "$p/manifest.json"
    tar -C "$p" -cf - files sessions artifacts manifest.json
}
receive() { bash "$REPO_DIR/openmono" receive > "$T/out" 2>&1; }
J="$HOME/openmono-jobs"
leftovers() { compgen -G "$J/.incoming-*" >/dev/null; }

package sess_1 shop | receive; rc=$?
check "refused while no model is set" '[[ $rc != 0 && ! -e $J ]] && grep -q "llm.endpoint" "$T/out"'
echo '{"llm":{"endpoint":"http://10.0.0.1:7474"}}' > "$HOME/.openmono/settings.json"
touch "$T/no-docker"; package sess_1 shop | receive; rc=$?; rm "$T/no-docker"
check "refused while the agent is not set up" '[[ $rc != 0 && ! -e $J ]] && grep -q "setup --agent" "$T/out"'

package sess_1 shop | receive; rc=$?
check "accepted" '[[ $rc == 0 ]]'
check "project unpacked" '[[ $(cat "$J/shop-sess_1/a.txt") == work ]]'
check "conversation and saved outputs installed" '[[ -f $HOME/.openmono/sessions/2026-01-01_sess_1.jsonl && -f $HOME/.openmono/sessions/2026-01-01_sess_1.checkpoints.json && -f $HOME/.openmono/artifacts/sess_1/tool-log/1.txt ]]'
check "private to this account" '[[ $(stat -c %a "$J" 2>/dev/null || stat -f %Lp "$J") == 700 ]]'
check "line-ending setting carried over" '[[ $(git -C "$J/shop-sess_1" config --local core.autocrlf) == true ]]'
check "started in its own tmux session" 'grep -q -- "new-session -d -s om-sess_1 -c $J/shop-sess_1 .*agent --resume sess_1 --moved-from" "$TMUX_LOG"'
cmd="$(grep -o 'WORKSPACE=.*--moved-from .*; echo; echo' "$TMUX_LOG" | sed 's/; echo; echo$//; s/^.*--moved-from //')"
check "source path is quoted for the shell" '[[ "$(eval "printf %s $cmd")" == "C:\\Work\\It'"'"'s \$(x)" ]]'
check "nothing left in staging" '! leftovers'
check "listed" 'bash "$REPO_DIR/openmono" jobs | grep -q "sess_1 .*closed.*shop-sess_1"'

echo newer > "$J/shop-sess_1/a.txt"
package sess_1 shop | receive; rc=$?
check "a second copy is refused and the first kept" '[[ $rc != 0 && $(cat "$J/shop-sess_1/a.txt") == newer ]] && ! leftovers'
package sess_2 shop > "$T/full.tar"
n="$(wc -c < "$T/full.tar")"
head -c $((n / 2)) "$T/full.tar" | receive; rc=$?
check "a package cut short is refused" '[[ $rc != 0 && ! -e $J/shop-sess_2 ]] && ! leftovers'
tar -C "$T/pkg" -cf - files sessions | receive; rc=$?
check "a package without its manifest is refused" '[[ $rc != 0 && ! -e $J/shop-sess_2 ]] && ! leftovers'
package sess_3 ../../evil | receive; rc=$?
check "a project name with a path in it is refused" '[[ $rc != 0 && ! -e $T/evil-sess_3 ]] && ! leftovers'
bash "$REPO_DIR/openmono" jobs open ../x > "$T/out" 2>&1; rc=$?
check "an unknown job is not opened" '[[ $rc != 0 ]] && grep -q "No such job" "$T/out"'

echo "pass=$pass fail=$fail"
[[ "$fail" == 0 ]]
