#!/bin/sh
# MntWatch helper. MntWatch.exe starts this as root inside the WSL distro and drives it over stdin, one
# tab-separated command per line. It only uses POSIX sh, coreutils/busybox, awk and mount, so it runs on
# Ubuntu, Debian, Alpine and friends without installing anything.
#
#   MOUNT  <target> <windows path> <options>   overmount a Windows folder with inode caching
#   UMOUNT <target>
#   N      <path>                              queue a path to nudge
#   X      <path>                              queue a path Windows says is gone (deleted, or renamed away)
#   F      <target> <seq>                      process everything queued for target, then answer ACK <seq> <count>;
#                                              before that, HELD <seq> <path> for each file left out (see hold)
#   SWEEP  <target> <seq>                      nudge every path under target (after a lost event)
#   STAT   <path>                              answer STAT <size> as Linux currently sees it (self-test)
#   SCAN                                       look for other WSL mount namespaces (see below)
#
# WSL keeps one mount namespace for programs started from elevated (administrator) Windows processes and one for
# the rest, so a mount made on one side is invisible on the other (issue #2). The helper finds the other
# namespaces by their WSL init processes and repeats every mount, nudge and unmount there through nsenter.
# It reports how many it bridges as NS <count>, or NS nonsenter when one exists but nsenter is missing.
#
# When stdin closes (MntWatch exited or was killed) every folder this helper mounted is unmounted again.
rm -f "$0"
# MntWatch being killed also breaks stdout. Without this, answering would kill the helper before it cleans up.
trap '' PIPE
VERSION=2
T=$(printf '\t')
# Not under /tmp when avoidable: systemd-tmpfiles deletes files there that haven't been touched for some days.
D=$(mktemp -d /run/mntwatch.XXXXXX 2>/dev/null || mktemp -d /tmp/mntwatch.XXXXXX) || exit 1
[ -n "$D" ] || exit 1
MOUNTS="$D/mounts" # target, windows path, options, owner, view (see do_mount); tab separated
NS="$D/ns"
: > "$MOUNTS"
: > "$NS"
: > "$D/n"
: > "$D/x"
: > "$D/p"
# MntWatch fills in the program for each processor.
case $(uname -m) in
  x86_64) PAGEDROP=@x86_64@ ;;
  aarch64) PAGEDROP=@aarch64@ ;;
  *) PAGEDROP="" ;;
esac
[ -z "$PAGEDROP" ] || { printf %s "$PAGEDROP" | base64 -d > "$D/pagedrop" && chmod 700 "$D/pagedrop"; } 2>/dev/null
SELF_NS=$(stat -L -c %i /proc/self/ns/mnt 2>/dev/null)
if command -v nsenter >/dev/null 2>&1; then NSENTER=nsenter
elif busybox --list 2>/dev/null | grep -qx nsenter; then NSENTER="busybox nsenter"
else NSENTER=""
fi
NS_SAID=0
SEEN=""
TICK=0

# How a nudge works: chown -h to the owner a path already has. That makes the kernel fetch fresh attributes from
# Windows (size, mtime) and raise IN_ATTRIB, which file watchers report as a change. It was chmod to the current
# mode up to 1.0.2, but Linux's idea of the mode can be out of date, and writing it back undid read-only flags
# set or cleared from Windows.
#
# $PLAIN <owner>: for mounts without "metadata", where every file has the mount's owner and Windows stores
# nothing. Reads paths on stdin.
PLAIN='tr "\n" "\0" | xargs -0 -r chown -h "$1" 2>/dev/null'

# $META <target>: for "metadata" mounts, where owners are stored per file. Reads "<type+mode> <mode> <owner> <path>"
# lines, with paths relative to target. chown clears setuid and setgid, so such files get chmod instead.
META='cd "$1" || exit; L=$(cat)
printf "%s\n" "$L" | awk "length(\$2) < 4 { print \$3 }" | sort -u | while read -r o; do
  printf "%s\n" "$L" | awk -v o="$o" "length(\$2) < 4 && \$3 == o" | cut -d" " -f4- | tr "\n" "\0" | xargs -0 -r chown -h "$o" 2>/dev/null
done
printf "%s\n" "$L" | awk "length(\$2) > 3 { print \$2 }" | sort -u | while read -r m; do
  printf "%s\n" "$L" | awk -v m="$m" "\$2 == m" | cut -d" " -f4- | tr "\n" "\0" | xargs -0 -r chmod "$m" 2>/dev/null
done'

# After a nudge the next lookup fetches the new size. Doing that lookup right away keeps the moment short in which a
# program that just opened the file for appending could have its idea of the size replaced by an older one.
SETTLE='tr "\n" "\0" | xargs -0 -r stat -c "" > /dev/null 2>&1'

# Programs that map a file (git does, for files over 32 KB) read it through Linux's page cache, and 9p never drops
# those pages by itself while the folder is mounted with inode caching: git add would store what the file held
# before the edit in Windows. So after the new size is in, pagedrop (a tiny program, source in pagedrop/pagedrop.c)
# drops them. It can't drop what a program has mapped at that moment; it prints those paths, and they are kept in
# $D/p and tried again on every SCAN. Without it, dropping the clean caches of the whole VM comes closest.
if [ -x "$D/pagedrop" ] && "$D/pagedrop" < /dev/null 2>/dev/null; then
  # Through /proc, because another namespace may have a different /run.
  DROP="exec /proc/$$/root$D/pagedrop"
else
  DROP='echo 3 > /proc/sys/vm/drop_caches'
fi

# $GONE <target> <remount options>: reads paths that no longer exist in Windows. If Linux still has one cached, it
# would keep showing a deleted file, and a renamed folder would stay broken under its new name, because the kernel
# has no other way to notice. Remounting in place drops the names cached for this folder only; open files,
# working directories and inotify watches stay valid. Checking many paths costs more than a remount.
GONE='n=0; while IFS= read -r p; do n=$((n+1))
if [ $n -gt 100 ] || [ -e "$p" ] || [ -L "$p" ]; then mount -o "$2" "$1"; break; fi; done'

say() { printf '%s\n' "$*"; }

# Runs a command in every other bridged namespace with file $1 as its input: in_ns <file> <command> [args...]
in_ns() {
  in=$1; shift
  [ -s "$NS" ] || return 0
  while read -r _ino pid <&3; do
    $NSENTER -t "$pid" -m -- "$@" < "$in" 2>/dev/null
  done 3< "$NS"
}

UNMOUNT='umount "$1" 2>/dev/null || umount -l "$1" 2>/dev/null'

drop_view() {
  [ -n "$1" ] || return 0
  umount "$1" 2>/dev/null || umount -l "$1" 2>/dev/null
  rmdir "$1" 2>/dev/null
}

cleanup() {
  while IFS="$T" read -r m _w _o _u v; do
    sh -c "$UNMOUNT" x "$m" < /dev/null
    in_ns /dev/null sh -c "$UNMOUNT" x "$m"
    [ "$v" = "$m" ] || drop_view "$v"
  done < "$MOUNTS"
  # Never recursive: a view that couldn't be unmounted holds the user's files.
  rm -f "${D:?}"/* 2>/dev/null
  rmdir "$D" 2>/dev/null
}

# The other WSL mount namespaces, as "<namespace inode> <lowest pid in it>". WSL's own processes (init, its
# plan9 server, session leaders, relays) all run the /init binary, which keeps out the private namespaces of
# systemd services and containers: those have no WSL process in them.
scan() {
  [ -n "$SELF_NS" ] || return 0
  # Same newest pid as after the last look: nothing started, so there's nothing new to find, and an idle distro
  # stops here without starting a process. Every 20th time (30 s) it looks anyway, in case something started during
  # the last look, and to notice when a namespace is gone.
  TICK=$(( (TICK + 1) % 20 ))
  read -r _a _b _c _d last < /proc/loadavg
  [ "$SEEN" != "$last" ] || [ $TICK = 0 ] || return 0
  find_namespaces
  read -r _a _b _c _d SEEN < /proc/loadavg
}

find_namespaces() {
  pids=$(ls -l /proc/[0-9]*/exe 2>/dev/null | awk '$NF == "/init" { split($(NF-2), a, "/"); print a[3] }')
  [ -n "$pids" ] || return 0
  found=$(for p in $pids; do stat -L -c "%i $p" "/proc/$p/ns/mnt" 2>/dev/null; done |
    awk -v self="$SELF_NS" '$1 != self && (!($1 in m) || $2 + 0 < m[$1] + 0) { m[$1] = $2 } END { for (i in m) print i, m[i] }' | sort)
  if [ -z "$found" ]; then
    if [ -s "$NS" ] || [ "$NS_SAID" != 0 ]; then : > "$NS"; NS_SAID=0; say "NS${T}0"; fi
    return 0
  fi
  if [ -z "$NSENTER" ]; then
    [ "$NS_SAID" = nonsenter ] || { NS_SAID=nonsenter; say "NS${T}nonsenter"; }
    return 0
  fi
  printf '%s\n' "$found" > "$NS.new"
  # Bring namespaces seen for the first time up to date with every folder mounted so far.
  cut -d' ' -f1 "$NS.new" | while read -r ino; do
    grep -q "^$ino " "$NS" && continue
    pid=$(grep "^$ino " "$NS.new" | cut -d' ' -f2)
    while IFS="$T" read -r m w o _u _v; do
      $NSENTER -t "$pid" -m -- mount -t drvfs "$w" "$m" -o "$o" < /dev/null 2>/dev/null
    done < "$MOUNTS"
  done
  mv "$NS.new" "$NS"
  n=$(wc -l < "$NS" | tr -d ' ')
  [ "$NS_SAID" = "$n" ] || { NS_SAID=$n; say "NS${T}$n"; }
}
trap 'cleanup; exit 0' HUP INT TERM

# Sets OPTS, OWNER and VIEW for a mounted target.
lookup() {
  OPTS=""; OWNER=""; VIEW=""
  while IFS="$T" read -r m _w o u v; do
    [ "$m" = "$1" ] && { OPTS=$o; OWNER=$u; VIEW=$v; }
  done < "$MOUNTS"
}

# Generic flags have to be repeated on a remount or they'd fall back to defaults (ro would become rw).
remount_options() {
  r=remount
  for f in ro noatime relatime nodev nosuid noexec; do
    case ",$OPTS," in *",$f,"*) r="$r,$f" ;; esac
  done
  printf %s "$r"
}

# Takes files that a Linux program has open for writing out of the queue. Refreshing such a file's size races with
# the program's own writes: an append could land on top of the previous one. Linux already knows what it wrote, and
# its watchers got the real event, so the nudge can wait. MntWatch queues the file again until it's closed.
# Programs in the other namespaces show the path without the mount point.
hold() {
  ls -l /proc/[0-9]*/fd 2>/dev/null | MW_T="$1" awk -v held="$D/h" '
    BEGIN { t = ENVIRON["MW_T"] }
    FILENAME != "-" { order[++n] = $0; want[$0] = 1; next }
    substr($1, 3, 1) == "w" && (i = index($0, " -> ")) {
      p = substr($0, i + 4)
      if (p in want) open[p] = 1
      else if ((t p) in want) open[t p] = 1
    }
    END { for (i = 1; i <= n; i++) if (order[i] in open) print order[i] > held; else print order[i] }' "$D/n" - > "$D/k"
  mv "$D/k" "$D/n"
  [ -s "$D/h" ] || return 0
  while IFS= read -r p; do say "HELD${T}$2${T}$p"; done < "$D/h"
  : > "$D/h"
}

# Drops the cached pages of the files listed in $1, and remembers the ones that are mapped for the next SCAN.
drop_pages() {
  { sh -c "$DROP" < "$1"; in_ns "$1" sh -c "$DROP"; cat "$D/p"; } 2>/dev/null | sort -u > "$D/p.new"
  mv "$D/p.new" "$D/p"
}

retry_pages() {
  [ -s "$D/p" ] || return 0
  mv "$D/p" "$D/p.old"
  : > "$D/p"
  drop_pages "$D/p.old"
}

flush() {
  lookup "$1"
  n=0
  if [ -n "$OWNER" ] && [ -s "$D/x" ]; then
    r=$(remount_options)
    sh -c "$GONE" x "$1" "$r" < "$D/x" 2>/dev/null
    in_ns "$D/x" sh -c "$GONE" x "$1" "$r"
  fi
  if [ -n "$OWNER" ] && [ -s "$D/n" ]; then
    hold "$1" "$2"
    n=$(wc -l < "$D/n" | tr -d ' ')
    if [ -n "$VIEW" ]; then
      # The owner and mode come from the view, which asks Windows every time; the target may have old ones cached.
      # Symlinks are left alone, since their attributes would be stored on whatever the server resolves.
      (cd "$VIEW" && MW_T="$1" awk 'BEGIN { l = length(ENVIRON["MW_T"]) } { print "." substr($0, l + 1) }' "$D/n" |
        tr '\n' '\0' | xargs -0 -r stat -c '%f %a %u:%g %n' 2>/dev/null) | grep -v '^a[0-9a-f][0-9a-f][0-9a-f] ' > "$D/m"
      if [ -s "$D/m" ]; then
        sh -c "$META" x "$1" < "$D/m"
        in_ns "$D/m" sh -c "$META" x "$1"
      fi
    else
      sh -c "$PLAIN" x "$OWNER" < "$D/n"
      in_ns "$D/n" sh -c "$PLAIN" x "$OWNER"
    fi
    sh -c "$SETTLE" < "$D/n"
    in_ns "$D/n" sh -c "$SETTLE"
    drop_pages "$D/n"
  fi
  : > "$D/n"
  : > "$D/x"
  say "ACK${T}$2${T}$n"
}

sweep() {
  lookup "$1"
  if [ -n "$OWNER" ]; then
    r=$(remount_options)
    mount -o "$r" "$1" 2>/dev/null
    in_ns /dev/null mount -o "$r" "$1"
    find "$1" -xdev -print > "$D/n" 2>/dev/null
  fi
  flush "$1" "$2"
}

do_mount() {
  if out=$(mount -t drvfs "$2" "$1" -o "$3" 2>&1); then
    view=""
    case ",$3," in
      *,metadata,*)
        # A second, uncached mount of the folder that only the helper uses.
        view=$(mktemp -d "$D/view.XXXXXX")
        if ! mount -t drvfs "$2" "$view" -o "${3%,cache=*},cache=0x5" 2>/dev/null; then
          rmdir "$view"
          view=$1
        fi ;;
    esac
    printf '%s\t%s\t%s\t%s\t%s\n' "$1" "$2" "$3" "$(stat -c %u:%g "$1")" "$view" >> "$MOUNTS"
    in_ns /dev/null mount -t drvfs "$2" "$1" -o "$3"
    say "OK${T}MOUNT${T}$1"
  else
    say "ERR${T}MOUNT${T}$1${T}$(printf '%s' "$out" | tr '\t\n' '  ')"
  fi
}

do_umount() {
  how=""
  lookup "$1"
  if ! umount "$1" 2>/dev/null; then
    # Something still has its working directory inside; detach now, the kernel finishes once it's free.
    umount -l "$1" 2>/dev/null && how="${T}lazy"
  fi
  in_ns /dev/null sh -c "$UNMOUNT" x "$1"
  [ "$VIEW" = "$1" ] || drop_view "$VIEW"
  MW_T="$1" awk -F "$T" '$1 != ENVIRON["MW_T"]' "$MOUNTS" > "$MOUNTS.new"
  mv "$MOUNTS.new" "$MOUNTS"
  say "OK${T}UMOUNT${T}$1$how"
}

say "HELLO${T}$VERSION${T}$(uname -r)"
awk -v t="$T" '$4 ~ /aname=drvfs/ || $3 == "drvfs" { print "DRVFS" t $2 t $4 }' /proc/mounts
say "READY"

while IFS= read -r line; do
  cmd=${line%%"$T"*}
  rest=${line#*"$T"}
  case "$cmd" in
    N) printf '%s\n' "$rest" >> "$D/n" ;;
    X) printf '%s\n' "$rest" >> "$D/x" ;;
    F) flush "${rest%%"$T"*}" "${rest#*"$T"}" ;;
    MOUNT)
      target=${rest%%"$T"*}; rest=${rest#*"$T"}
      win=${rest%%"$T"*}; opts=${rest#*"$T"}
      do_mount "$target" "$win" "$opts" ;;
    UMOUNT) do_umount "$rest" ;;
    SWEEP) sweep "${rest%%"$T"*}" "${rest#*"$T"}" ;;
    STAT) say "STAT${T}$(stat -c %s "$rest" 2>/dev/null || echo -1)" ;;
    SCAN) retry_pages; scan ;;
  esac
done
cleanup
