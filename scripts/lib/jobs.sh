# shellcheck shell=bash
# Jobs moved to this machine with /send. Sourced by ../../openmono.
#
# `openmono receive` (run over SSH by the sender) reads one package from stdin, see
# src/OpenMono.Cli/Session/JobPackage.cs. Each job gets its own private folder:
#
#   ~/openmono-jobs/<project>-<session id>/        the project, opened as the workspace
#   ~/openmono-jobs/.jobs/<session id>             path of that folder (one line)
#
# and its own tmux session, so it keeps running after the sender disconnects. Everything
# lives in the home folder of the account that signed in: one account per person keeps
# their jobs apart.

OM_JOBS_DIR="${OPENMONO_JOBS_DIR:-$HOME/openmono-jobs}"

_om_job_id_ok() { [[ "$1" =~ ^[A-Za-z0-9_-]{1,64}$ ]]; }

# Checked before anything is read, so a server that is not ready refuses at once.
_om_jobs_ready() {
    local c
    for c in tmux tar jq git docker; do
        command -v "$c" &>/dev/null || { err "$c is not installed on this server."; return 1; }
    done
    if ! docker image inspect openmono-agent:latest &>/dev/null; then
        err "OpenMono is not ready for $(id -un) on this server: Docker is not reachable or the agent is not built. Run: openmono setup --agent"
        return 1
    fi
    if [[ -z "$(jq -r '.llm.endpoint // empty' "$(_om_cfg settings.json)" 2>/dev/null)" ]]; then
        err "No AI model is set for $(id -un) on this server. Run: openmono config set llm.endpoint <url>"
        return 1
    fi
}

_om_job_running() { tmux has-session -t "=om-$1" 2>/dev/null; }

# _om_job_start <id> <folder> [source dir]: run the agent in a detached tmux session.
# The shell afterwards keeps an error message readable instead of closing with it.
_om_job_start() {
    local id="$1" dir="$2" from="${3:-}" cmd
    cmd="$(printf '%q agent --resume %q' "$REPO_DIR/openmono" "$id")"
    [[ -n "$from" ]] && cmd+="$(printf ' --moved-from %q' "$from")"
    tmux -u new-session -d -s "om-$id" -c "$dir" -x 200 -y 50 \
        "$(printf 'WORKSPACE=%q %s; echo; echo "OpenMono has stopped. Type exit to close this job."; exec bash' "$dir" "$cmd")"
}

cmd_receive() {
    unset TMUX
    _om_jobs_ready || return 1
    umask 077
    mkdir -p "$OM_JOBS_DIR/.jobs" || return 1
    chmod 700 "$OM_JOBS_DIR"

    local stage
    stage="$(mktemp -d "$OM_JOBS_DIR/.incoming-XXXXXX")" || return 1
    # shellcheck disable=SC2064
    trap "rm -rf -- $(printf %q "$stage")" EXIT
    trap 'exit 1' HUP INT TERM

    if ! tar -xf - -C "$stage" --no-same-owner; then
        err "The job could not be unpacked: the connection dropped or the disk is full. Nothing was kept."
        return 1
    fi
    local manifest="$stage/manifest.json" id project from crlf
    if [[ ! -f "$manifest" ]] || [[ "$(jq -r '.version' "$manifest" 2>/dev/null)" != 1 ]]; then
        err "The job arrived incomplete, or from a different OpenMono version. Nothing was kept."
        return 1
    fi
    id="$(jq -r '.session_id' "$manifest")"
    project="$(jq -r '.project' "$manifest")"
    from="$(jq -r '.source_dir' "$manifest")"
    crlf="$(jq -r '.autocrlf // empty' "$manifest")"
    if ! _om_job_id_ok "$id" || [[ ! "$project" =~ ^[A-Za-z0-9_][A-Za-z0-9._-]*$ ]] \
        || ! compgen -G "$stage/sessions/*_${id}.jsonl" >/dev/null; then
        err "The job package is not valid. Nothing was kept."
        return 1
    fi

    local data="$HOME/.openmono" dest="$OM_JOBS_DIR/$project-$id"
    if [[ -e "$OM_JOBS_DIR/.jobs/$id" || -e "$dest" ]] || compgen -G "$data/sessions/*_${id}.jsonl" >/dev/null; then
        err "This job is already on the server, and it may have moved on since. Open it with: openmono jobs open $id"
        return 1
    fi

    mkdir -p "$stage/files" "$data/sessions" "$data/artifacts"
    # Git for Windows usually sets core.autocrlf outside the repository. Without it here,
    # every file checked out with Windows line endings would show up as changed.
    if [[ -d "$stage/files/.git" && "$crlf" =~ ^(true|input|false)$ ]] \
        && ! git -C "$stage/files" config --local --get core.autocrlf >/dev/null; then
        git -C "$stage/files" config --local core.autocrlf "$crlf"
    fi

    mv "$stage/files" "$dest" || return 1
    [[ -d "$stage/artifacts" ]] && mv "$stage/artifacts" "$data/artifacts/$id"
    mv "$stage/sessions/"*"_${id}."* "$data/sessions/" || return 1
    printf '%s\n' "$dest" > "$OM_JOBS_DIR/.jobs/$id"

    if ! _om_job_start "$id" "$dest" "$from"; then
        err "The job arrived but did not start. Start it on the server with: openmono jobs open $id"
        return 1
    fi
    ok "Job $id is running in $dest"
}

cmd_jobs() {
    unset TMUX # when called inside another tmux, still use this account's own jobs
    case "${1:-list}" in
        list)
            local f id found=0
            for f in "$OM_JOBS_DIR/.jobs/"*; do
                [[ -f "$f" ]] || continue
                found=1; id="$(basename "$f")"
                printf '  %-22s %-8s %s\n' "$id" "$(_om_job_running "$id" && echo open || echo closed)" "$(cat "$f")"
            done
            if [[ "$found" == 0 ]]; then info "No jobs have been moved here. Send one with /send from another computer."
            else info "Open one with: openmono jobs open <id>"; fi
            ;;
        open)
            local id="${2:-}" dir
            if ! _om_job_id_ok "$id" || [[ ! -f "$OM_JOBS_DIR/.jobs/$id" ]]; then
                err "No such job: ${id:-(none given)}. List them with: openmono jobs"
                return 1
            fi
            dir="$(cat "$OM_JOBS_DIR/.jobs/$id")"
            if ! _om_job_running "$id"; then
                [[ -d "$dir" ]] || { err "The job's folder is gone: $dir"; return 1; }
                # Closed or lost to a restart: reopen where it stopped, without prompting the AI.
                _om_job_start "$id" "$dir" || return 1
            fi
            info "To leave it running, press Ctrl+B and then D."
            exec tmux -u attach-session -t "=om-$id"
            ;;
        *)
            err "Usage: openmono jobs [list | open <id>]"
            return 1
            ;;
    esac
}
