/* Private DVD worker supervisor. No stdout protocol: worker inherits all media pipes.
 * argv: owner PID, owner Windows FILETIME, worker executable, worker arguments.
 * Released under the plugin's license. */
#ifdef _WIN32
#ifndef UNICODE
#define UNICODE
#endif
#ifndef _UNICODE
#define _UNICODE
#endif
#include <windows.h>
#include <stdio.h>
#include <stdlib.h>
#include <wchar.h>

static wchar_t *command(int argc, wchar_t **argv) {
    size_t size = 1;
    for (int i = 3; i < argc; i++) size += 2 * wcslen(argv[i]) + 4;
    wchar_t *result = calloc(size, sizeof(wchar_t)), *p = result;
    if (!p) return NULL;
    for (int i = 3; i < argc; i++) {
        if (i > 3) *p++ = L' ';
        *p++ = L'"';
        const wchar_t *s = argv[i];
        while (*s) {
            size_t slashes = 0;
            while (*s == L'\\') { slashes++; s++; }
            size_t count = (*s == L'"' || !*s) ? 2 * slashes : slashes;
            while (count--) *p++ = L'\\';
            if (*s == L'"') *p++ = L'\\';
            if (*s) *p++ = *s++;
        }
        *p++ = L'"';
    }
    *p = 0; return result;
}
int wmain(int argc, wchar_t **argv) {
    if (argc < 4) return 125;
    HANDLE owner = OpenProcess(SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION, FALSE, wcstoul(argv[1], NULL, 10));
    FILETIME created, exited, kernel, user;
    if (!owner || !GetProcessTimes(owner, &created, &exited, &kernel, &user) ||
        (((unsigned long long)created.dwHighDateTime << 32) | created.dwLowDateTime) != _wcstoui64(argv[2], NULL, 10) ||
        WaitForSingleObject(owner, 0) != WAIT_TIMEOUT) return 125;
    HANDLE job = CreateJobObjectW(NULL, NULL);
    JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits = {0};
    limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
    if (!job || !SetInformationJobObject(job, JobObjectExtendedLimitInformation, &limits, sizeof(limits))) return 125;
    STARTUPINFOEXW startup = {0}; PROCESS_INFORMATION child = {0};
    startup.StartupInfo.cb = sizeof(startup); startup.StartupInfo.dwFlags = STARTF_USESTDHANDLES;
    startup.StartupInfo.hStdInput = GetStdHandle(STD_INPUT_HANDLE);
    startup.StartupInfo.hStdOutput = GetStdHandle(STD_OUTPUT_HANDLE);
    startup.StartupInfo.hStdError = GetStdHandle(STD_ERROR_HANDLE);
    SIZE_T bytes = 0;
    InitializeProcThreadAttributeList(NULL, 1, 0, &bytes);
    startup.lpAttributeList = malloc(bytes);
    if (!startup.lpAttributeList || !InitializeProcThreadAttributeList(startup.lpAttributeList, 1, 0, &bytes) ||
        !UpdateProcThreadAttribute(startup.lpAttributeList, 0, PROC_THREAD_ATTRIBUTE_JOB_LIST, &job, sizeof(job), NULL, NULL)) return 125;
    wchar_t *line = command(argc, argv);
    /* Creation-time containment: there is no separate assign-job step during
     * which killing this supervisor could strand an uncontained worker. */
    if (!line || !CreateProcessW(NULL, line, NULL, NULL, TRUE,
        EXTENDED_STARTUPINFO_PRESENT | CREATE_SUSPENDED | CREATE_NO_WINDOW, NULL, NULL, &startup.StartupInfo, &child)) {
        fwprintf(stderr, L"DVD process guard: cannot start worker (Windows error %lu).\n", GetLastError());
        return 125;
    }
    free(line); DeleteProcThreadAttributeList(startup.lpAttributeList); free(startup.lpAttributeList);
#ifdef STARFIN_GUARD_TEST_STARTUP
    /* Test-only build can hold the protected child before its first instruction. */
    fwprintf(stderr, L"protected-child:%lu\n", child.dwProcessId); fflush(stderr);
    WaitForSingleObject(owner, INFINITE);
    return 125;
#endif
    if (WaitForSingleObject(owner, 0) != WAIT_TIMEOUT || ResumeThread(child.hThread) == (DWORD)-1) {
        TerminateProcess(child.hProcess, 125); WaitForSingleObject(child.hProcess, 5000); return 125;
    }
    CloseHandle(child.hThread);
    CloseHandle(startup.StartupInfo.hStdInput); CloseHandle(startup.StartupInfo.hStdOutput); CloseHandle(startup.StartupInfo.hStdError);
    HANDLE waits[] = {owner, child.hProcess};
    DWORD which = WaitForMultipleObjects(2, waits, FALSE, INFINITE), code = 125;
    if (which == WAIT_OBJECT_0 + 1) GetExitCodeProcess(child.hProcess, &code);
    CloseHandle(job); /* also catches descendants left behind after normal worker exit */
    WaitForSingleObject(child.hProcess, 5000);
    CloseHandle(child.hProcess); CloseHandle(owner); return (int)code;
}
#else
#define _GNU_SOURCE
#include <sys/types.h>
#include <sys/wait.h>
#include <sys/prctl.h>
#include <unistd.h>
#include <poll.h>
#include <signal.h>
#include <stdlib.h>
#include <stdio.h>
#include <errno.h>

int main(int argc, char **argv) {
    if (argc < 4) return 125;
    pid_t owner = (pid_t)strtol(argv[1], NULL, 10), guardian = getpid();
    if (owner <= 0 || getppid() != owner) return 125;
    /* PID 1 is a valid owner in a container. Its exit tears down the PID
     * namespace, so it cannot leave a surviving orphan confused with init. */
    /* Watch the process parent, not the .NET spawning thread. After owner death
     * we are permanently reparented, so this cannot mistake a reused PID for
     * the original owner and also works on kernels without pidfd_open. */
    if (prctl(PR_SET_CHILD_SUBREAPER, 1)) { perror("DVD process guard: subreaper"); return 125; }
    pid_t child = fork();
    if (child < 0) return 125;
    if (child == 0) {
        /* The guardian is single-threaded, so PDEATHSIG is reliable here. */
        if (setpgid(0, 0) || prctl(PR_SET_PDEATHSIG, SIGKILL) || getppid() != guardian) _exit(125);
        execvp(argv[3], argv + 3);
        perror("DVD process guard: exec"); _exit(125);
    }
    setpgid(child, child);
    close(0); close(1); close(2);
    int status = 0, code = 125;
    for (;;) {
        /* Keep the exited child waitable until group cleanup, reserving its PID
         * so termination can never hit a replacement process/group. */
        siginfo_t info = {0};
        int done = waitid(P_PID, child, &info, WEXITED | WNOHANG | WNOWAIT);
        if (done == 0 && info.si_pid == child) { code = info.si_code == CLD_EXITED ? info.si_status : 128 + info.si_status; break; }
        if (done < 0 && errno != EINTR) break;
        int ready = poll(NULL, 0, 100);
        if (getppid() != owner || ready > 0 || (ready < 0 && errno != EINTR)) break;
    }
    kill(-child, SIGKILL); kill(child, SIGKILL);
    while (waitpid(-1, &status, 0) > 0 || errno == EINTR) { }
    return code;
}
#endif
