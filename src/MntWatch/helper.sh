#!/bin/sh
# MntWatch helper. MntWatch.exe starts this as root inside the WSL distro and drives it over stdin, one
# tab-separated command per line. It only uses POSIX sh, coreutils/busybox, awk and mount, so it runs on
# Ubuntu, Debian, Alpine and friends without installing anything.
#
#   MOUNT  <target> <windows path> <options>   overmount a Windows folder with inode caching
#   UMOUNT <target>
#   N      <path>                              queue a path to nudge
#   X      <path>                              queue a path Windows says is gone (deleted, or renamed away)
#   G      <path>                              queue a .git folder for GIT
#   GIT    <target>                            the queued ones are all .git folders in target (see gitmounts)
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
: > "$D/g"
: > "$D/git"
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

# How a nudge works: pagedrop does it (see nudge in pagedrop.c); PLAIN, META and SETTLE are for when it can't run.
# It is a chown -h to the owner a path already has. That makes the kernel fetch fresh attributes from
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
  RUN="exec /proc/$$/root$D/pagedrop \"\$@\""
  DROP="$RUN"
else
  RUN=""
  DROP='echo 3 > /proc/sys/vm/drop_caches'
fi

# Git replaces its files by renaming a lock file that always has the same name, many times a second. A nudge that lands
# in the middle of that would give Linux the attributes of the wrong file, and git an index that looks damaged. So
# .git folders stay on the mount WSL made itself, where Linux always asks Windows and nothing has to be nudged: they
# are bound from there on top of the watched folder. (A mount of their own would keep a handle open in Windows, and
# then the folder around it can't be renamed.)
#
# gitmounts <target> <base> <remount options>: makes the mounts match the list of paths on stdin. Base is the folder as WSL mounted it.
# When a folder with a .git in it is renamed, the mount moves along but still leads to the old name, so where it leads
# is compared too.
cat > "$D/gitmounts" <<'MWGIT'
MW_T="$1" MW_B="$2" awk '
  function plain(x) { gsub(/\\040/, " ", x); gsub(/\\011/, "\t", x); gsub(/\\134/, "\\", x); return x }
  BEGIN { t = ENVIRON["MW_T"] "/"; b = ENVIRON["MW_B"] }
  FILENAME == "-" { want[$0] = 1; next }
  { split($0, f, " "); m = plain(f[5]) }
  m == b { root = plain(f[4]); if (root == "/") root = "" }
  substr(m, 1, length(t)) == t && m ~ /\/\.git$/ { leads[++n] = plain(f[4]); at[n] = m }
  END {
    for (i = 1; i <= n; i++) {
      m = at[i]
      if (m in want && !(m in have) && leads[i] == root "/" substr(m, length(t) + 1)) have[m] = 1
      else print "U " m
    }
    # In between, because Linux may still have the name a folder had before it was renamed in Windows, and a mount in
    # it keeps that name alive.
    for (m in want) if (!(m in have) && !r++) print "R "
    for (m in want) if (!(m in have)) print "M " m
  }' - /proc/self/mountinfo | while IFS= read -r line; do
  m=${line#??}
  case "$line" in
    U*) umount -l "$m" ;;
    R*) mount -o "$3" "$1" ;;
    # Without HEAD it's being deleted, and a mount would get in the way.
    *) [ ! -e "$2${m#"$1"}/HEAD" ] || mount --bind "$2${m#"$1"}" "$m" ;;
  esac < /dev/null 2>/dev/null
done
MWGIT
# Through /proc, because another namespace may have a different /run.
GITMOUNTS="/proc/$$/root$D/gitmounts"
# Runs before a folder is mounted: BASE <target> <base>
BASE='mkdir -p "$2" && mount --bind "$1" "$2"'
UNBASE='umount -l "$1"; rmdir "$1"'

base() { printf '%s/base.%s' "$D" "$(printf %s "$1" | cksum | tr -cd 0-9)"; }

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

# git_mounts <target> <file with the list>
git_mounts() {
  lookup "$1"
  sh "$GITMOUNTS" "$1" "$(base "$1")" "$(remount_options)" < "$2"
  in_ns "$2" sh "$GITMOUNTS" "$1" "$(base "$1")" "$(remount_options)"
}

drop_base() {
  sh -c "$UNBASE" x "$(base "$1")" 2>/dev/null
  in_ns /dev/null sh -c "$UNBASE" x "$(base "$1")"
}

drop_view() {
  [ -n "$1" ] || return 0
  umount "$1" 2>/dev/null || umount -l "$1" 2>/dev/null
  rmdir "$1" 2>/dev/null
}

cleanup() {
  # Not m and v: git_mounts uses lookup, which sets those.
  while IFS="$T" read -r t _w _o _u tv; do
    git_mounts "$t" /dev/null
    sh -c "$UNMOUNT" x "$t" < /dev/null
    in_ns /dev/null sh -c "$UNMOUNT" x "$t"
    [ "$tv" = "$t" ] || drop_view "$tv"
    drop_base "$t"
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
      $NSENTER -t "$pid" -m -- sh -c "$BASE" x "$m" "$(base "$m")" < /dev/null 2>/dev/null
      $NSENTER -t "$pid" -m -- mount -t drvfs "$w" "$m" -o "$o" < /dev/null 2>/dev/null
      MW_T="$m" awk -F "$T" '$1 == ENVIRON["MW_T"] { print $2 }' "$D/git" |
        $NSENTER -t "$pid" -m -- sh "$GITMOUNTS" "$m" "$(base "$m")" "$(lookup "$m"; remount_options)" 2>/dev/null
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

# Makes Linux forget the names it cached for a folder; open files, working directories and inotify watches stay valid.
# That's needed whenever a name went away:
#   - Deleted or renamed in Windows: Linux would keep showing it, and a renamed folder would stay broken under its new
#     name.
#   - Renamed in Linux: 9p's handles still point at the old name. When there is a new file with that name by then (git
#     writes index.lock and renames it to index, every time), a nudge would fetch the attributes of the wrong file, and
#     index would read as damaged or missing.
remount() {
  r=$(remount_options)
  mount -o "$r" "$1" 2>/dev/null
  in_ns /dev/null mount -o "$r" "$1"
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

# Drops the cached pages of the files listed in $1, and remembers the ones that are mapped for the next SCAN. With
# pagedrop's nudge arguments after that, it nudges them first.
drop_pages() {
  list=$1; shift
  { sh -c "$DROP" x "$@" < "$list" || : > "$D/broken"; in_ns "$list" sh -c "$DROP" x "$@"; cat "$D/p"; } 2>/dev/null |
    sort -u > "$D/p.new"
  mv "$D/p.new" "$D/p"
}

# Everyone else who has a program running, and so may have renamed something.
others() {
  stat -c %u /proc/[0-9]* 2>/dev/null | sort -u | grep -vx "${OWNER%:*}"
}

retry_pages() {
  [ -s "$D/p" ] || return 0
  mv "$D/p" "$D/p.old"
  : > "$D/p"
  drop_pages "$D/p.old" pages
}

flush() {
  lookup "$1"
  n=0
  [ ! -s "$D/n" ] || [ -z "$OWNER" ] || hold "$1" "$2"
  # After hold, so that as little time as possible passes between this and the nudges.
  [ ! -s "$D/x" ] || [ -z "$OWNER" ] || remount "$1"
  if [ -n "$OWNER" ] && [ -s "$D/n" ]; then
    n=$(wc -l < "$D/n" | tr -d ' ')
    if [ -n "$RUN" ]; then
      how=nudge
      case ",$OPTS," in *,metadata,*) how=meta ;; esac
      who=""
      [ ! -s "$D/x" ] || who=$(others)
      drop_pages "$D/n" $how "${OWNER%:*}" "${OWNER#*:}" $who
      if [ -e "$D/broken" ]; then
        rm -f "$D/broken"
        remount "$1"
      fi
    elif [ -n "$VIEW" ]; then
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
    if [ -z "$RUN" ]; then
      sh -c "$SETTLE" < "$D/n"
      in_ns "$D/n" sh -c "$SETTLE"
      drop_pages "$D/n"
    fi
  fi
  : > "$D/n"
  : > "$D/x"
  say "ACK${T}$2${T}$n"
}

sweep() {
  lookup "$1"
  if [ -n "$OWNER" ]; then
    remount "$1"
    find "$1" -xdev -print > "$D/n" 2>/dev/null
  fi
  flush "$1" "$2"
}

do_mount() {
  sh -c "$BASE" x "$1" "$(base "$1")" 2>/dev/null
  in_ns /dev/null sh -c "$BASE" x "$1" "$(base "$1")"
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
    drop_base "$1"
    say "ERR${T}MOUNT${T}$1${T}$(printf '%s' "$out" | tr '\t\n' '  ')"
  fi
}

do_git() {
  git_mounts "$1" "$D/g"
  { MW_T="$1" awk -F "$T" '$1 != ENVIRON["MW_T"]' "$D/git"; MW_T="$1" awk '{ print ENVIRON["MW_T"] "\t" $0 }' "$D/g"; } > "$D/k"
  mv "$D/k" "$D/git"
  : > "$D/g"
}

do_umount() {
  how=""
  : > "$D/g"
  do_git "$1"
  lookup "$1"
  if ! umount "$1" 2>/dev/null; then
    # Something still has its working directory inside; detach now, the kernel finishes once it's free.
    umount -l "$1" 2>/dev/null && how="${T}lazy"
  fi
  in_ns /dev/null sh -c "$UNMOUNT" x "$1"
  [ "$VIEW" = "$1" ] || drop_view "$VIEW"
  drop_base "$1"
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
    G) printf '%s\n' "$rest" >> "$D/g" ;;
    GIT) do_git "$rest" ;;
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
