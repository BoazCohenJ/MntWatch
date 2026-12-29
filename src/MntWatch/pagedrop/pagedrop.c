// pagedrop: makes Linux forget what it cached of files that were changed from Windows.
//
// Programs that map a file (git does, above 32 KB) read it through Linux's page cache, and in a folder MntWatch
// mounted, 9p keeps those pages for as long as it knows the file. Nothing in a shell can drop them properly:
//
//   1. posix_fadvise(DONTNEED) drops the pages, but the kernel also remembers where the file ended when it first
//      saw it (netfs zero_point) and fills everything mapped past that point with zeros, without asking Windows.
//   2. That mark only moves when a page behind it is dropped. So this loads the end of the file once, and drops
//      it again. Only the last 64 KB at most is read, however big the file is.
//
// It also does the nudge itself, because that takes looking at files as another user (see nudge).
//
// Usage: pagedrop nudge <uid> <gid> [uid...]   nudge files in a folder of this owner, then drop their pages. The other
//                                              users are those that may have renamed files there.
//        pagedrop meta <uid> <gid> [uid...]    the same for "metadata" mounts, where every file has its own owner
//        pagedrop pages                        only drop pages
// Reads paths from stdin (a file, because a long list is shared by several processes), one per line. Prints those that
// still have cached pages, because a program has them mapped right now; the helper tries these again later. Exits with
// 3 when a file that is there can't be reached, which takes a remount to repair.
//
// With a path as argument it prints that file instead, read through a mapping like git does. The self-test uses that.
//
// No libc, so it runs on every distro. Built by build.ps1; CI checks that the committed binaries match this source.

typedef unsigned long u64;
typedef unsigned int u32;

#if defined(__x86_64__)
enum { WRITE = 1, CLOSE = 3, MMAP = 9, MUNMAP = 11, PREAD = 17, MADVISE = 28, NANOSLEEP = 35, CLONE = 56, EXIT = 60, WAIT4 = 61,
       SETFSUID = 122, FADVISE = 221, FCHOWNAT = 260, FCHMODAT = 268, OPENAT = 257, STATX = 332, CACHESTAT = 451 };
static long sys(long n, long a, long b, long c, long d, long e, long f) {
  register long r10 __asm__("r10") = d;
  register long r8 __asm__("r8") = e;
  register long r9 __asm__("r9") = f;
  __asm__ volatile("syscall" : "+a"(n) : "D"(a), "S"(b), "d"(c), "r"(r10), "r"(r8), "r"(r9) : "rcx", "r11", "memory");
  return n;
}
// The kernel enters with a 16-byte aligned stack; a function expects it 8 bytes off.
__asm__(".globl _start\n_start:\n xor %ebp,%ebp\n mov %rsp,%rdi\n call run\n hlt\n");
#define O_NOFOLLOW 0400000
#elif defined(__aarch64__)
enum { FCHMODAT = 53, FCHOWNAT = 54, OPENAT = 56, CLOSE = 57, WRITE = 64, PREAD = 67, EXIT = 93, NANOSLEEP = 101, SETFSUID = 151, MUNMAP = 215, CLONE = 220, MMAP = 222,
       FADVISE = 223, MADVISE = 233, WAIT4 = 260, STATX = 291, CACHESTAT = 451 };
static long sys(long n, long a, long b, long c, long d, long e, long f) {
  register long x8 __asm__("x8") = n;
  register long x0 __asm__("x0") = a;
  register long x1 __asm__("x1") = b;
  register long x2 __asm__("x2") = c;
  register long x3 __asm__("x3") = d;
  register long x4 __asm__("x4") = e;
  register long x5 __asm__("x5") = f;
  __asm__ volatile("svc 0" : "+r"(x0) : "r"(x8), "r"(x1), "r"(x2), "r"(x3), "r"(x4), "r"(x5) : "memory", "cc");
  return x0;
}
__asm__(".globl _start\n_start:\n mov x29,#0\n mov x0,sp\n bl run\n");
#define O_NOFOLLOW 0100000
#endif

#define O_NONBLOCK 04000
#define O_CLOEXEC 02000000
#define AT_FDCWD (-100)
#define DONTNEED 4
#define MADV_POPULATE_READ 22
#define TAIL 0x10000UL

// The parts of struct statx that are used; the kernel fills 256 bytes.
struct statx {
  u32 mask, blksize;
  u64 attributes;
  u32 nlink, uid, gid;
  unsigned short mode, pad;
  u64 ino, size;
  u64 rest[26];
};

static char in[65536], path[4100];

static u32 owner, group, others[64];
static int count, meta, broken;

static long look(const char *p, u32 uid, struct statx *st) {
  sys(SETFSUID, uid, 0, 0, 0, 0, 0);
  // AT_SYMLINK_NOFOLLOW, STATX_BASIC_STATS
  long e = sys(STATX, AT_FDCWD, (long)p, 0x100, 0x7ff, (long)st, 0);
  sys(SETFSUID, 0, 0, 0, 0, 0, 0);
  return e;
}

// Marks the attributes Linux has of a file as out of date. An owner and group of -1 change nothing and raise no event,
// but on a file with setuid or setgid they would clear those.
static long expire(const char *p, u32 uid, struct statx *st) {
  if ((st->mode & 0170000) != 0040000 && (st->mode & 06000)) return 0;
  sys(SETFSUID, uid, 0, 0, 0, 0, 0);
  long e = sys(FCHOWNAT, AT_FDCWD, (long)p, -1, -1, 0x100, 0);
  sys(SETFSUID, 0, 0, 0, 0, 0, 0);
  return e;
}

// The nudge: a chown to the owner a file already has. That makes the kernel fetch fresh attributes from Windows and
// tell file watchers.
//
// 9p keeps a handle per user for every name it has cached. After a rename in Linux those handles still point at the
// old name. The kernel only finds out when it refreshes the attributes through such a handle: Windows says there is
// no such file, and the kernel forgets the name and looks it up again. If root is the first to refresh them, through
// its own handle, they count as up to date, and the user gets "No such file or directory" for a file that is there
// (issue #3). So the owner of the folder always looks before root does, and again after the nudge.
static void nudge(const char *p) {
  static struct statx st;
  if (look(p, owner, &st) == -2) {
    // Gone, or the user's handle is dead and root's isn't.
    if (look(p, 0, &st) != 0) return;
    expire(p, 0, &st);
    if (look(p, owner, &st) == -2) return;
  }
  for (int i = 0; i < count; i++) {
    expire(p, owner, &st);
    look(p, others[i], &st);
  }
  if (meta) {
    // The owner has to be the one Windows has now, or the nudge would write back an old one. Symlinks are left alone,
    // since their attributes would be stored on whatever the server resolves.
    expire(p, owner, &st);
    if (look(p, owner, &st) != 0 || (st.mode & 0170000) == 0120000) return;
  }
  for (int again = 0; again < 2; again++) {
    long e;
    // chown clears setuid and setgid.
    if (meta && (st.mode & 06000)) e = sys(FCHMODAT, AT_FDCWD, (long)p, st.mode & 07777, 0, 0, 0);
    else e = sys(FCHOWNAT, AT_FDCWD, (long)p, meta ? st.uid : owner, meta ? st.gid : group, 0x100, 0);
    if (e != -2) break;
    // Root's handle can be dead just as well.
    if (again) broken |= look(p, owner, &st) == 0;
    else if (expire(p, owner, &st) != 0) return;
  }
  // Fetching the new size right away keeps the moment short in which a program that just opened the file for appending
  // could have its idea of the size replaced by an older one.
  look(p, owner, &st);
}

static int regular(const char *p, int fd, u64 *size) {
  static struct statx st;
  // AT_EMPTY_PATH | AT_SYMLINK_NOFOLLOW, STATX_TYPE | STATX_SIZE
  if (sys(STATX, fd, (long)p, 0x1100, 0x201, (long)&st, 0) != 0) return 0;
  *size = st.size;
  return (st.mode & 0170000) == 0100000 && st.size > 0;
}

static void load_end(int fd, u64 size) {
  u64 from = (size - 1) & ~(TAIL - 1);
  long m = sys(MMAP, 0, size - from, 1 /* PROT_READ */, 2 /* MAP_PRIVATE */, fd, from);
  if (m < 0 && m > -4096) return;
  // Unlike touching the memory, this returns an error when the file has shrunk in the meantime.
  sys(MADVISE, m, size - from, MADV_POPULATE_READ, 0, 0, 0);
  sys(MUNMAP, m, size - from, 0, 0, 0, 0);
}

// Returns 1 when pages are left.
static int drop(const char *p) {
  u64 size, all[2] = {0, 0}, cached[5];
  if (!regular(p, AT_FDCWD, &size)) return 0;
  long fd = sys(OPENAT, AT_FDCWD, (long)p, O_NOFOLLOW | O_NONBLOCK | O_CLOEXEC, 0, 0, 0);
  if (fd < 0) return 0;
  int left = 0;
  for (int i = 0; i < 4; i++) {
    if (!regular("", fd, &size)) break;
    sys(FADVISE, fd, 0, 0, DONTNEED, 0, 0);
    load_end(fd, size);
    sys(FADVISE, fd, 0, 0, DONTNEED, 0, 0);
    cached[0] = 0;
    // Kernels before 6.5 can't tell; then one round has to do.
    if (sys(CACHESTAT, fd, (long)all, (long)cached, 0, 0, 0) != 0) cached[0] = 0;
    left = cached[0] != 0;
    if (!left) break;
    long wait[2] = {0, 2000000};
    sys(NANOSLEEP, (long)wait, 0, 0, 0, 0, 0);
  }
  sys(CLOSE, fd, 0, 0, 0, 0, 0);
  return left;
}

static int show(const char *p) {
  u64 size;
  long fd = sys(OPENAT, AT_FDCWD, (long)p, O_CLOEXEC, 0, 0, 0);
  if (fd < 0 || !regular("", fd, &size)) return 1;
  long m = sys(MMAP, 0, size, 1, 2, fd, 0);
  if (m < 0 && m > -4096) return 1;
  for (u64 done = 0; done < size;) {
    long n = sys(WRITE, 1, m + done, size - done, 0, 0, 0);
    if (n <= 0) return 1;
    done += n;
  }
  return 0;
}

// Handles every line whose number is `mine` modulo `workers`.
static void work(long mine, long workers, int pages) {
  long n, len = 0, line = 0;
  for (u64 at = 0; (n = sys(PREAD, 0, (long)in, sizeof in, at, 0, 0)) > 0; at += n) {
    for (long i = 0; i < n; i++) {
      if (in[i] != '\n') {
        if (len < 4097) path[len] = in[i];
        len++;
        continue;
      }
      if (line++ % workers == mine && len > 0 && len < 4096) {
        path[len] = 0;
        if (!pages) {
          nudge(path);
        } else if (drop(path)) {
          path[len] = '\n';
          sys(WRITE, 1, (long)path, len + 1, 0, 0, 0);
        }
      }
      len = 0;
    }
  }
}

static int is(const char *a, const char *b) {
  while (*a && *a == *b) a++, b++;
  return *a == *b;
}

static u32 number(const char *c) {
  u32 n = 0;
  while (*c >= '0' && *c <= '9') n = n * 10 + (*c++ - '0');
  return n;
}

// sp points at what the kernel left on the stack: argc, then argv.
__attribute__((used)) void run(long *sp) {
  const char **argv = (const char **)(sp + 1);
  if (sp[0] == 2 && !is(argv[1], "pages")) sys(EXIT, show(argv[1]), 0, 0, 0, 0, 0);
  int nudging = sp[0] > 3;
  if (nudging) {
    meta = is(argv[1], "meta");
    owner = number(argv[2]);
    group = number(argv[3]);
    for (long a = 4; a < sp[0] && count < 64; a++) others[count++] = number(argv[a]);
  }
  // Most of the time goes into waiting for Windows, so long lists go faster with several processes.
  long workers = 1, mine = 0;
  if (sys(PREAD, 0, (long)in, 1, 4096, 0, 0) == 1) {
    workers = 4;
    for (long i = 1; i < workers; i++) {
      long child = sys(CLONE, 17 /* SIGCHLD: a plain fork */, 0, 0, 0, 0, 0);
      if (child == 0) {
        mine = i;
        break;
      }
      if (child < 0) {
        if (nudging) work(i, workers, 0);
        work(i, workers, 1);
      }
    }
  }
  // All nudges first, because dropping pages can take longer.
  if (nudging) work(mine, workers, 0);
  work(mine, workers, 1);
  int status;
  if (mine == 0 && workers > 1)
    while (sys(WAIT4, -1, (long)&status, 0, 0, 0, 0) > 0) broken |= status != 0;
  sys(EXIT, broken ? 3 : 0, 0, 0, 0, 0, 0);
}
