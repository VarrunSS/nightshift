#!/usr/bin/env bash
# commit-msg hook: checks the mechanical rules of Nightshift's commit messages.
#
# It checks that the subject is present, starts with a capital letter, does not end with a full
# stop, is at most 72 characters, and that a body (if any) starts after a blank line. Whether the
# subject is imperative, starts with the right verb or carries an issue reference is left to the
# author and the reviewer: a script cannot judge those. See "Commit messages" in CONTRIBUTING.md.
#
# usage: scripts/check-commit-msg.sh <message-file>   (lefthook passes the file as {1})
set -euo pipefail

file="${1:-}"
if [ -z "$file" ] || [ ! -f "$file" ]; then
  echo "commit-msg: give the path of the message file" >&2
  exit 2
fi

# Read the message the way git will keep it: drop comment lines and Windows line endings.
msg=()
while IFS= read -r line || [ -n "$line" ]; do
  line="${line%$'\r'}"
  case "$line" in '#'*) continue ;; esac
  msg+=("$line")
done < "$file"

subject="${msg[0]:-}"

# Commits that git or a tool writes are not authored, so they are not held to the rules.
case "$subject" in
  "Merge "* | "Revert "* | "fixup! "* | "squash! "* | "amend! "*) exit 0 ;;
esac

problems=()

if [ -z "$subject" ]; then
  problems+=("the subject is empty")
else
  if [ "${#subject}" -gt 72 ]; then
    problems+=("the subject is ${#subject} characters; the limit is 72 (aim for 50)")
  fi
  if [[ ! "$subject" =~ ^[A-Z] ]]; then
    problems+=("the subject must start with a capital letter")
  fi
  if [[ "$subject" == *. ]]; then
    problems+=("the subject must not end with a full stop")
  fi
fi

# Anything after the subject needs a blank line between them.
if [ "${#msg[@]}" -gt 1 ] && [ -n "${msg[1]}" ]; then
  problems+=("leave a blank line between the subject and the body")
fi

if [ "${#problems[@]}" -gt 0 ]; then
  for p in "${problems[@]}"; do
    echo "commit-msg: $p" >&2
  done
  echo "commit-msg: rules are in CONTRIBUTING.md, under \"Commit messages\"" >&2
  exit 1
fi
