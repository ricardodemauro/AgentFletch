#!/bin/bash
# Offline test of the documented Bash block. Never run the SDK.
set -eu
umask 077
work=$(mktemp -d /dev/shm/demo-nss.XXXXXXXX)
block=$(sed -n '/^\*\*Chromium still rejects/,/^)$/p' "${1:-web/Demo/START-HERE.md}" | sed -n '/^($/,/^)$/p')
[[ $block == '('* && $block == *'--check --trust'* ]]
dotnet() {
  [[ $DOTNET_DEV_CERTS_NSSDB_PATHS == "$HOME/.local/share/pki/nssdb" ]] || exit 2
  echo "$*" >> "$calls"
  [[ $name != trust-failed ]]
}
export -f dotnet
for name in normal ancestor-link db-link cert-link writable-parent writable-db writable-cert foreign-home hardlink hidden-link override trust-failed; do
  unset DOTNET_DEV_CERTS_NSSDB_PATHS
  export name HOME="$work/$name" calls="$work/$name.log"
  db=$HOME/.local/share/pki/nssdb
  case $name in
    ancestor-link) mkdir "$HOME" "$work/local"; ln -s "$work/local" "$HOME/.local";;
    db-link) mkdir -p "$HOME/.local/share/pki" "$work/db"; ln -s "$work/db" "$db";;
  esac
  mkdir -p "$db"
  case $name in
    cert-link) touch "$work/cert"; ln -s "$work/cert" "$db/cert9.db";;
    *) touch "$db/cert9.db";;
  esac
  case $name in
    writable-parent) chmod 0770 "$HOME/.local/share";;
    writable-db) chmod 0702 "$db";;
    writable-cert) chmod 0620 "$db/cert9.db";;
    override) export DOTNET_DEV_CERTS_NSSDB_PATHS="$work/other-db";;
    foreign-home) HOME=/dev/shm;;
    hardlink) ln "$db/cert9.db" "$work/other";;
    hidden-link) ln -s "$work/absent" "$db/.link";;
  esac
  # The only executable commands on PATH are these read-only GNU utilities.
  if [[ ! -d $work/bin ]]; then
    mkdir "$work/bin"
    for tool in stat realpath find; do ln -s "$(type -P "$tool")" "$work/bin/$tool"; done
  fi
  status=0
  BASH_ENV= PATH="$work/bin" /bin/bash --noprofile --norc -c "$block" || status=$?
  echo "$name status=$status stub=$([[ -e $calls ]] && echo yes || echo no)"
  case $name in
    normal) [[ $status == 0 && $(cat "$calls") == $'dev-certs https --trust\ndev-certs https --check --trust' ]];;
    trust-failed) [[ $status != 0 && $(cat "$calls") == 'dev-certs https --trust' ]];;
    *) [[ $status != 0 && ! -e $calls ]];;
  esac
done
