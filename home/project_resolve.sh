#!/bin/bash
# project_resolve.sh -- which project a folder belongs to; registers the folder as a project when
# nothing claims it and it looks like one. The rules are in ~/.claude/consolidator/projects.sql.
#
#   bash ~/.claude/project_resolve.sh [--no-register] [DIR]
#     prints one line: <id>\t<slug>\t<matched|registered|none>\t<folder it matched or registered>
#
# session_boot.sh sources this file and calls resolve_project, which sets:
#   PROJECT_ID (a number, or NULL), PROJECT_SLUG, PROJECT_STATUS (matched|registered|none),
#   PROJECT_HOME (the project folder that matched or was registered), and SVN_UUID,
#   SVN_PROJECT_PATH, SVN_BRANCH for an SVN working copy.

MEMDB="${MEMDB:-{{MEMDB_POSIX}}}"

pr_sql() { "$MEMDB" -N -e "$1" 2>/dev/null; }
pr_q() { printf '%s' "$1" | sed "s/'/''/g"; }

# 'E:/Dir/Sub': forward slashes, upper-case drive letter, no trailing slash.
pr_norm() {
  local p="$1"
  if command -v cygpath >/dev/null 2>&1; then p=$(cygpath -m "$p" 2>/dev/null || printf '%s' "$p"); fi
  p=$(printf '%s' "$p" | sed -e 's|\\|/|g' -e 's|^/\([a-zA-Z]\)\(/.*\)\{0,1\}$|\1:\2|' -e 's|/*$||')
  case "$p" in ?:*) p="$(printf '%s' "${p:0:1}" | tr 'a-z' 'A-Z')${p:1}" ;; esac
  printf '%s' "$p"
}

pr_lower() { printf '%s' "$1" | tr 'A-Z' 'a-z'; }

# ConceptCore -> concept-core, nova2 -> nova2, DOOM-master -> doom-master
pr_slug() {
  printf '%s' "$1" | sed -E 's/([a-z0-9])([A-Z])/\1-\2/g; s/([A-Z]+)([A-Z][a-z])/\1-\2/g' | tr 'A-Z' 'a-z' |
    sed -E 's/[^a-z0-9]+/-/g; s/^-+//; s/-+$//' | cut -c1-60 | sed -E 's/-+$//'
}

# Longest project_paths row that is DIR or above it -> "id<TAB>slug<TAB>path"
pr_match() {
  local n; n=$(pr_q "$(pr_lower "$1")")
  pr_sql "SELECT p.id, p.slug, pp.path FROM project_paths pp JOIN projects p ON p.id = pp.project_id
          WHERE p.is_active = 1
            AND ('$n' = lower(pp.path) OR substr('$n', 1, length(pp.path) + 1) = lower(pp.path) || '/')
          ORDER BY length(pp.path) DESC, pp.id LIMIT 1;"
}

# Folders boot must never register: home, ~/.claude, AppData (the app's scratch folders), temp,
# drive roots, and consolidation_config project_exclude (';'-separated, subfolders included).
pr_excluded() {
  local h; h=$(pr_lower "$1")
  local home; home=$(pr_lower "$(pr_norm "${USERPROFILE:-$HOME}")")
  [ ${#h} -le 3 ] && return 0
  [ "$h" = "$home" ] && return 0
  case "$h/" in
    "$home/.claude/"*|*/appdata/*|*/temp/*|*/tmp/*|*/windows/*|*/program\ files*) return 0 ;;
  esac
  local ex e
  ex=$(pr_sql "SELECT cfg_value FROM consolidation_config WHERE cfg_key = 'project_exclude';")
  local IFS=';'
  for e in $ex; do
    e=$(pr_lower "$(pr_norm "$(printf '%s' "$e" | sed 's/^ *//; s/ *$//')")")
    [ -z "$e" ] && continue
    case "$h/" in "$e/"*) return 0 ;; esac
  done
  return 1
}

# The folder that would be registered for DIR, or nothing.
pr_home() {
  local dir="$1" norm="$2" home="" common
  if [ -n "$SVN_WC_ROOT" ]; then
    home=$(pr_norm "$SVN_WC_ROOT")
  else
    common=$(git -C "$dir" rev-parse --path-format=absolute --git-common-dir 2>/dev/null)
    if [ -n "$common" ]; then
      common=$(pr_norm "$common")
      if [ "${common##*/}" = ".git" ]; then home="${common%/.git}"     # main working tree, for worktrees too
      else home=$(pr_norm "$(git -C "$dir" rev-parse --show-toplevel 2>/dev/null)"); fi
    fi
  fi
  if [ -z "$home" ]; then
    # Directly under a projects folder: a folder that already holds another project's root.
    local parents p rest
    parents=$(pr_sql "SELECT DISTINCT rtrim(rtrim(path, replace(path, '/', '')), '/') FROM project_paths
                      WHERE kind = 'root' AND path LIKE '%/%';")
    local ln; ln=$(pr_lower "$norm")
    while IFS= read -r p; do
      [ -z "$p" ] && continue
      pr_excluded "$p" && continue                       # never a drive root or the home folder
      case "$ln" in "$(pr_lower "$p")/"*)
        rest="${norm:${#p}+1}"
        home="$p/${rest%%/*}" ;;
      esac
      [ -n "$home" ] && break
    done <<< "$parents"
  fi
  [ -z "$home" ] && return 0
  pr_excluded "$home" && return 0
  printf '%s' "$home"
}

# Register HOME as a project (registered_by 'folder'); idempotent if another boot got there first.
pr_register() {
  local home="$1" name slug base n=1
  name="${home##*/}"
  base=$(pr_slug "$name")
  [ -z "$base" ] && return 0
  slug="$base"
  while [ "$(pr_sql "SELECT EXISTS (SELECT 1 FROM projects WHERE slug = '$(pr_q "$slug")');")" = "1" ]; do
    n=$((n + 1)); slug="$base-$n"
  done
  local H S N U P
  H=$(pr_q "$home"); S=$(pr_q "$slug"); N=$(pr_q "$name")
  if [ -n "$SVN_UUID" ]; then U="'$(pr_q "$SVN_UUID")'"; P="'$(pr_q "$SVN_PROJECT_PATH")'"; else U=NULL; P=NULL; fi
  "$MEMDB" -N -e "BEGIN IMMEDIATE;
    INSERT INTO projects (slug, name, registered_by, svn_uuid, svn_project_path)
      SELECT '$S', '$N', 'folder', $U, $P WHERE NOT EXISTS (SELECT 1 FROM project_paths WHERE path = '$H');
    INSERT INTO project_paths (project_id, path, kind)
      SELECT id, '$H', 'root' FROM projects WHERE slug = '$S'
         AND NOT EXISTS (SELECT 1 FROM project_paths WHERE path = '$H');
    COMMIT;" >/dev/null 2>&1
}

resolve_project() {
  local dir="${1:-$(pwd)}" register="${2:-1}" norm m
  PROJECT_ID="NULL"; PROJECT_SLUG=""; PROJECT_STATUS="none"; PROJECT_HOME=""
  SVN_UUID=""; SVN_PROJECT_PATH=""; SVN_BRANCH=""; SVN_WC_ROOT=""
  norm=$(pr_norm "$dir")

  # SVN working copy: match by repository UUID + project path, wherever it is checked out.
  local info rel
  if command -v svn >/dev/null 2>&1 && info=$(svn info "$dir" 2>/dev/null); then
    SVN_UUID=$(echo "$info" | grep "^Repository UUID:" | sed 's/Repository UUID: //' | tr -d '\r')
    SVN_WC_ROOT=$(echo "$info" | grep "^Working Copy Root Path:" | sed 's/Working Copy Root Path: //' | tr -d '\r')
    rel=$(echo "$info" | grep "^Relative URL:" | sed 's/Relative URL: \^//' | tr -d '\r')
    # /Project/trunk/..., /Project/branches/name/..., /trunk/..., /branches/name/...
    if echo "$rel" | grep -qE "^/[^/]+/trunk"; then
      SVN_PROJECT_PATH=$(echo "$rel" | sed 's|^/\([^/]*\)/trunk.*|\1|'); SVN_BRANCH="trunk"
    elif echo "$rel" | grep -qE "^/[^/]+/branches/"; then
      SVN_PROJECT_PATH=$(echo "$rel" | sed 's|^/\([^/]*\)/branches/.*|\1|')
      SVN_BRANCH=$(echo "$rel" | sed 's|^/[^/]*/branches/\([^/]*\).*|\1|')
    elif echo "$rel" | grep -qE "^/trunk"; then
      SVN_BRANCH="trunk"
    elif echo "$rel" | grep -qE "^/branches/"; then
      SVN_BRANCH=$(echo "$rel" | sed 's|^/branches/\([^/]*\).*|\1|')
    else
      SVN_PROJECT_PATH=$(echo "$rel" | sed 's|^/\([^/]*\).*|\1|'); SVN_BRANCH="unknown"
    fi
    if [ -n "$SVN_UUID" ]; then
      m=$(pr_sql "SELECT id, slug, '' FROM projects WHERE is_active = 1 AND svn_uuid = '$(pr_q "$SVN_UUID")'
                  AND IFNULL(svn_project_path, '') = '$(pr_q "$SVN_PROJECT_PATH")' LIMIT 1;")
    fi
  fi

  [ -z "$m" ] && m=$(pr_match "$norm")
  if [ -n "$m" ]; then
    IFS=$'\t' read -r PROJECT_ID PROJECT_SLUG PROJECT_HOME <<< "$m"
    PROJECT_STATUS="matched"
    return 0
  fi
  [ "$register" = "1" ] || return 0

  local home; home=$(pr_home "$dir" "$norm")
  [ -z "$home" ] && return 0
  pr_register "$home"
  m=$(pr_match "$norm")
  if [ -n "$m" ]; then
    IFS=$'\t' read -r PROJECT_ID PROJECT_SLUG PROJECT_HOME <<< "$m"
    PROJECT_STATUS="registered"
  fi
}

if [ "${BASH_SOURCE[0]}" = "$0" ]; then
  REG=1
  if [ "$1" = "--no-register" ]; then REG=0; shift; fi
  resolve_project "${1:-$(pwd)}" "$REG"
  printf '%s\t%s\t%s\t%s\n' "$PROJECT_ID" "$PROJECT_SLUG" "$PROJECT_STATUS" "$PROJECT_HOME"
fi
