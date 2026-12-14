/*
 * ideviceafc - small, script-friendly AFC client for Ultra iDevice.
 *
 * Why not afcclient? afcclient prints its errors to stdout and still exits with
 * code 0, and its listing output is meant for a terminal. A GUI that runs it as a
 * child process cannot tell success from failure that way (a failed upload was
 * reported as "File sent"). This tool:
 *   - writes errors to stderr and exits with a non-zero code on any failure,
 *   - prints one machine-readable line per entry (type, size, name),
 *   - flushes stdout after every line,
 *   - handles non-ASCII (UTF-8) local paths on Windows.
 *
 * Usage:
 *   ideviceafc -u UDID ls    REMOTE_DIR            -> "d|f|l|o<TAB>size<TAB>name" per entry
 *   ideviceafc -u UDID info  REMOTE_PATH           -> same format, one line
 *   ideviceafc -u UDID get   REMOTE_FILE LOCAL_FILE
 *   ideviceafc -u UDID put   LOCAL_FILE  REMOTE_FILE  -> verifies the size afterwards
 *   ideviceafc -u UDID rm    REMOTE_PATH           (folders are removed with contents)
 *   ideviceafc -u UDID mkdir REMOTE_DIR
 *   ideviceafc -u UDID pull  REMOTE_DIR LOCAL_DIR  -> recursive copy to the PC;
 *        prints "TOTAL n" first, then "FILE i relative/path" before each file.
 *   ideviceafc -u UDID mv    REMOTE_FROM REMOTE_TO  (rename on the device)
 *   ideviceafc -u UDID notify NAME [NAME...]       (post system notifications over
 *        notification_proxy, e.g. com.apple.itunes-mobdev.syncDidFinish — what
 *        iTunes sends after a sync so the Music app re-reads its library)
 *
 * Exit codes: 0 ok, 1 usage, 2 device not found, 3 AFC service failed,
 *             4 remote error, 5 local file error, 6 verification failed.
 *
 * Part of Ultra iDevice (Demir Ajvazi), GPL-3.0. Uses libimobiledevice (LGPL).
 */
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <stdint.h>
#include <libimobiledevice/libimobiledevice.h>
#include <libimobiledevice/afc.h>
#include <libimobiledevice/notification_proxy.h>

#ifdef _WIN32
#include <windows.h>
#include <shellapi.h>
#include <direct.h>
#include <wchar.h>
#else
#include <sys/stat.h>
#include <sys/types.h>
#endif

static afc_client_t afc = NULL;

/* ── local files with UTF-8 names (Windows needs the wide API) ───────────── */
#ifdef _WIN32
static wchar_t *to_wide(const char *s)
{
    int n = MultiByteToWideChar(CP_UTF8, 0, s, -1, NULL, 0);
    wchar_t *w = (wchar_t *)malloc(sizeof(wchar_t) * (n > 0 ? n : 1));
    if (n > 0) MultiByteToWideChar(CP_UTF8, 0, s, -1, w, n); else w[0] = 0;
    return w;
}
static char *to_utf8(const wchar_t *w)
{
    int n = WideCharToMultiByte(CP_UTF8, 0, w, -1, NULL, 0, NULL, NULL);
    char *s = (char *)malloc(n > 0 ? n : 1);
    if (n > 0) WideCharToMultiByte(CP_UTF8, 0, w, -1, s, n, NULL, NULL); else s[0] = 0;
    return s;
}
#endif

static FILE *local_open(const char *path, const char *mode)
{
#ifdef _WIN32
    wchar_t *wp = to_wide(path), *wm = to_wide(mode);
    FILE *f = _wfopen(wp, wm);
    free(wp); free(wm);
    return f;
#else
    return fopen(path, mode);
#endif
}

static void local_mkdir(const char *path)
{
#ifdef _WIN32
    wchar_t *wp = to_wide(path);
    _wmkdir(wp);
    free(wp);
#else
    mkdir(path, 0755);
#endif
}

/* Creates every folder along a local path (like mkdir -p). */
static void local_mkdirs(const char *path)
{
    char *tmp = strdup(path);
    for (char *p = tmp + 1; *p; p++) {
        if (*p == '/' || *p == '\\') {
            char c = *p; *p = 0;
            if (!(strlen(tmp) == 2 && tmp[1] == ':')) local_mkdir(tmp);
            *p = c;
        }
    }
    local_mkdir(tmp);
    free(tmp);
}

/* ── remote helpers ──────────────────────────────────────────────────────── */
static int remote_stat(const char *path, char *type, uint64_t *size)
{
    char **info = NULL;
    *type = 'o'; *size = 0;
    if (afc_get_file_info(afc, path, &info) != AFC_E_SUCCESS || !info) return -1;
    for (int i = 0; info[i] && info[i + 1]; i += 2) {
        if (!strcmp(info[i], "st_size")) *size = strtoull(info[i + 1], NULL, 10);
        else if (!strcmp(info[i], "st_ifmt")) {
            if (!strcmp(info[i + 1], "S_IFDIR")) *type = 'd';
            else if (!strcmp(info[i + 1], "S_IFREG")) *type = 'f';
            else if (!strcmp(info[i + 1], "S_IFLNK")) *type = 'l';
        }
    }
    afc_dictionary_free(info);
    return 0;
}

static char *join(const char *dir, const char *name, char sep)
{
    size_t a = strlen(dir), b = strlen(name);
    char *r = (char *)malloc(a + b + 2);
    memcpy(r, dir, a);
    if (a == 0 || (dir[a - 1] != '/' && dir[a - 1] != '\\')) r[a++] = sep;
    memcpy(r + a, name, b + 1);
    return r;
}

static void print_entry(char type, uint64_t size, const char *name)
{
    printf("%c\t%llu\t%s\n", type, (unsigned long long)size, name);
    fflush(stdout);
}

static int cmd_ls(const char *path)
{
    char **list = NULL;
    afc_error_t e = afc_read_directory(afc, path, &list);
    if (e != AFC_E_SUCCESS) {
        fprintf(stderr, "ERROR: cannot list '%s' (AFC error %d)\n", path, (int)e);
        return 4;
    }
    for (int i = 0; list && list[i]; i++) {
        if (!strcmp(list[i], ".") || !strcmp(list[i], "..")) continue;
        char *full = join(path, list[i], '/');
        char t; uint64_t sz;
        if (remote_stat(full, &t, &sz) != 0) { t = 'o'; sz = 0; }
        print_entry(t, sz, list[i]);
        free(full);
    }
    if (list) afc_dictionary_free(list);
    return 0;
}

static int cmd_info(const char *path)
{
    char t; uint64_t sz;
    if (remote_stat(path, &t, &sz) != 0) {
        fprintf(stderr, "ERROR: '%s' does not exist\n", path);
        return 4;
    }
    const char *base = strrchr(path, '/');
    print_entry(t, sz, base ? base + 1 : path);
    return 0;
}

static int copy_from_device(const char *remote, const char *local)
{
    uint64_t h = 0;
    afc_error_t e = afc_file_open(afc, remote, AFC_FOPEN_RDONLY, &h);
    if (e != AFC_E_SUCCESS) {
        fprintf(stderr, "ERROR: cannot open '%s' on the device (AFC error %d)\n", remote, (int)e);
        return 4;
    }
    FILE *f = local_open(local, "wb");
    if (!f) {
        afc_file_close(afc, h);
        fprintf(stderr, "ERROR: cannot create local file '%s'\n", local);
        return 5;
    }
    char *buf = (char *)malloc(1 << 20);
    int rc = 0;
    for (;;) {
        uint32_t got = 0;
        e = afc_file_read(afc, h, buf, 1 << 20, &got);
        if (e != AFC_E_SUCCESS) { fprintf(stderr, "ERROR: read failed (AFC error %d)\n", (int)e); rc = 4; break; }
        if (got == 0) break;
        if (fwrite(buf, 1, got, f) != got) { fprintf(stderr, "ERROR: cannot write to '%s'\n", local); rc = 5; break; }
    }
    free(buf);
    fclose(f);
    afc_file_close(afc, h);
    return rc;
}

static int cmd_put(const char *local, const char *remote)
{
    FILE *f = local_open(local, "rb");
    if (!f) { fprintf(stderr, "ERROR: cannot open local file '%s'\n", local); return 5; }
    uint64_t h = 0;
    afc_error_t e = afc_file_open(afc, remote, AFC_FOPEN_WRONLY, &h);
    if (e != AFC_E_SUCCESS) {
        fclose(f);
        fprintf(stderr, "ERROR: cannot create '%s' on the device (AFC error %d)\n", remote, (int)e);
        return 4;
    }
    char *buf = (char *)malloc(1 << 20);
    uint64_t total = 0;
    int rc = 0;
    for (;;) {
        size_t n = fread(buf, 1, 1 << 20, f);
        if (n == 0) break;
        uint32_t off = 0;
        while (off < n) {
            uint32_t w = 0;
            e = afc_file_write(afc, h, buf + off, (uint32_t)(n - off), &w);
            if (e != AFC_E_SUCCESS || w == 0) { fprintf(stderr, "ERROR: write failed (AFC error %d)\n", (int)e); rc = 4; break; }
            off += w;
        }
        if (rc) break;
        total += n;
    }
    free(buf);
    fclose(f);
    afc_file_close(afc, h);
    if (rc) return rc;

    /* Verify: the file must exist on the device with the same size. */
    char t; uint64_t sz;
    if (remote_stat(remote, &t, &sz) != 0 || t != 'f' || sz != total) {
        fprintf(stderr, "ERROR: the file did not arrive complete on the device (%llu of %llu bytes)\n",
                (unsigned long long)sz, (unsigned long long)total);
        return 6;
    }
    printf("OK\t%llu\n", (unsigned long long)total);
    fflush(stdout);
    return 0;
}

static int cmd_rm(const char *path)
{
    afc_error_t e = afc_remove_path_and_contents(afc, path);
    if (e != AFC_E_SUCCESS) {
        fprintf(stderr, "ERROR: cannot delete '%s' (AFC error %d)\n", path, (int)e);
        return 4;
    }
    return 0;
}

static int cmd_mkdir(const char *path)
{
    afc_error_t e = afc_make_directory(afc, path);
    if (e != AFC_E_SUCCESS) {
        fprintf(stderr, "ERROR: cannot create folder '%s' (AFC error %d)\n", path, (int)e);
        return 4;
    }
    return 0;
}

/* Recursive pull: first count, then copy, so the app can show "file i of n". */
static int pull_index = 0;

static int walk(const char *remote, const char *rel, const char *localroot, int count_only, int *count)
{
    char **list = NULL;
    if (afc_read_directory(afc, remote, &list) != AFC_E_SUCCESS) return 0;  /* unreadable folder: skip */
    int rc = 0;
    for (int i = 0; list && list[i] && rc == 0; i++) {
        if (!strcmp(list[i], ".") || !strcmp(list[i], "..")) continue;
        char *r = join(remote, list[i], '/');
        char *rl = rel[0] ? join(rel, list[i], '/') : strdup(list[i]);
        char t; uint64_t sz;
        if (remote_stat(r, &t, &sz) == 0) {
            if (t == 'd') {
                rc = walk(r, rl, localroot, count_only, count);
            } else if (t == 'f') {
                if (count_only) (*count)++;
                else {
                    pull_index++;
                    printf("FILE\t%d\t%s\n", pull_index, rl);
                    fflush(stdout);
                    char *lp = join(localroot, rl, '/');
#ifdef _WIN32
                    for (char *p = lp; *p; p++) if (*p == '/') *p = '\\';
#endif
                    char *slash = strrchr(lp, '\\');
                    if (!slash) slash = strrchr(lp, '/');
                    if (slash) { char c = *slash; *slash = 0; local_mkdirs(lp); *slash = c; }
                    rc = copy_from_device(r, lp);
                    free(lp);
                }
            }
        }
        free(r); free(rl);
    }
    if (list) afc_dictionary_free(list);
    return rc;
}

static int cmd_pull(const char *remote, const char *local)
{
    char t; uint64_t sz;
    if (remote_stat(remote, &t, &sz) != 0 || t != 'd') {
        fprintf(stderr, "ERROR: '%s' is not a folder on the device\n", remote);
        return 4;
    }
    int count = 0;
    walk(remote, "", local, 1, &count);
    printf("TOTAL\t%d\n", count);
    fflush(stdout);
    local_mkdirs(local);
    return walk(remote, "", local, 0, &count);
}

static int cmd_mv(const char *from, const char *to)
{
    afc_error_t e = afc_rename_path(afc, from, to);
    if (e != AFC_E_SUCCESS) {
        fprintf(stderr, "ERROR: cannot rename '%s' to '%s' (AFC error %d)\n", from, to, (int)e);
        return 4;
    }
    return 0;
}

static int cmd_notify(idevice_t dev, char **names, int n)
{
    np_client_t np = NULL;
    if (np_client_start_service(dev, &np, "ideviceafc") != NP_E_SUCCESS || !np) {
        fprintf(stderr, "ERROR: could not start the notification service\n");
        return 3;
    }
    int rc = 0;
    for (int i = 0; i < n; i++) {
        if (np_post_notification(np, names[i]) != NP_E_SUCCESS) {
            fprintf(stderr, "ERROR: could not post %s\n", names[i]);
            rc = 4;
        } else {
            printf("POSTED\t%s\n", names[i]);
            fflush(stdout);
        }
    }
    np_client_free(np);
    return rc;
}

static int usage(void)
{
    fprintf(stderr, "Usage: ideviceafc -u UDID ls|info|get|put|rm|mkdir|pull|mv|notify ARGS\n");
    return 1;
}

static int run(int argc, char **argv)
{
    const char *udid = NULL;
    int i = 1;
    for (; i < argc; i++) {
        if (!strcmp(argv[i], "-u") && i + 1 < argc) udid = argv[++i];
        else break;
    }
    if (i >= argc) return usage();
    const char *cmd = argv[i];
    char **a = argv + i + 1;
    int n = argc - i - 1;

    idevice_t dev = NULL;
    if (idevice_new(&dev, udid) != IDEVICE_E_SUCCESS || !dev) {
        fprintf(stderr, "ERROR: device not found\n");
        return 2;
    }
    if (!strcmp(cmd, "notify")) {   /* ne treba AFC */
        int r = n >= 1 ? cmd_notify(dev, a, n) : usage();
        idevice_free(dev);
        fflush(stdout); fflush(stderr);
        return r;
    }
    if (afc_client_start_service(dev, &afc, "ideviceafc") != AFC_E_SUCCESS || !afc) {
        fprintf(stderr, "ERROR: could not start the file service on the device (is it trusted?)\n");
        idevice_free(dev);
        return 3;
    }

    int rc;
    if (!strcmp(cmd, "ls") && n >= 1) rc = cmd_ls(a[0]);
    else if (!strcmp(cmd, "info") && n >= 1) rc = cmd_info(a[0]);
    else if (!strcmp(cmd, "get") && n >= 2) rc = copy_from_device(a[0], a[1]);
    else if (!strcmp(cmd, "put") && n >= 2) rc = cmd_put(a[0], a[1]);
    else if (!strcmp(cmd, "rm") && n >= 1) rc = cmd_rm(a[0]);
    else if (!strcmp(cmd, "mkdir") && n >= 1) rc = cmd_mkdir(a[0]);
    else if (!strcmp(cmd, "pull") && n >= 2) rc = cmd_pull(a[0], a[1]);
    else if (!strcmp(cmd, "mv") && n >= 2) rc = cmd_mv(a[0], a[1]);
    else rc = usage();

    afc_client_free(afc);
    idevice_free(dev);
    fflush(stdout);
    fflush(stderr);
    return rc;
}

int main(int argc, char **argv)
{
#ifdef _WIN32
    /* Windows passes argv in the ANSI code page; take the real UTF-16 command
       line instead, so names like "Ćevapi.jpg" survive. */
    int wargc = 0;
    LPWSTR *wargv = CommandLineToArgvW(GetCommandLineW(), &wargc);
    if (wargv) {
        char **u = (char **)malloc(sizeof(char *) * (wargc + 1));
        for (int i = 0; i < wargc; i++) u[i] = to_utf8(wargv[i]);
        u[wargc] = NULL;
        LocalFree(wargv);
        return run(wargc, u);
    }
#endif
    return run(argc, argv);
}
