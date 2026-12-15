// VeinServerWrapper.cs
// Wraps VeinServer-Win64-Test.exe for headless Windows service managers (e.g. AMP 3).
// Reads "stop" from stdin and delivers a Win32 CTRL_C_EVENT to VeinServer-Win64-Test.exe's
// console so Unreal Engine flushes its logs and shuts the server down cleanly (saving the
// world). The server's stdout/stderr are relayed to this process's stdout/stderr so AMP
// keeps receiving the server console output.
//
// Compile (built-in .NET 4.x compiler):
//   C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /out:VeinServerWrapper.exe VeinServerWrapper.cs
//
// Optional debug logging (disabled by default):
//   Set environment variable VEIN_WRAPPER_LOG=1 (or "true"), or pass --wrapper-log.

using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

class VeinServerWrapper
{
    const int STD_INPUT_HANDLE = -10;
    const int STD_OUTPUT_HANDLE = -11;
    const int STD_ERROR_HANDLE = -12;
    const uint CTRL_C_EVENT = 0;
    const uint STARTF_USESTDHANDLES = 0x00000100;
    const uint GENERIC_READ = 0x80000000;
    const uint FILE_SHARE_READ = 0x00000001;
    const uint FILE_SHARE_WRITE = 0x00000002;
    const uint OPEN_EXISTING = 3;
    const uint DUPLICATE_SAME_ACCESS = 0x00000002;
    const uint HANDLE_FLAG_INHERIT = 0x00000001;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct STARTUPINFO
    {
        public int cb;
        public string lpReserved;
        public string lpDesktop;
        public string lpTitle;
        public int dwX, dwY, dwXSize, dwYSize;
        public int dwXCountChars, dwYCountChars, dwFillAttribute;
        public uint dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool FreeConsole();

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool AttachConsole(int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetConsoleCtrlHandler(IntPtr HandlerRoutine, bool Add);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GenerateConsoleCtrlEvent(uint dwCtrlEvent, uint dwProcessGroupId);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetConsoleMode(IntPtr hConsoleHandle, out uint lpMode);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetHandleInformation(IntPtr hObject, out uint lpdwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DuplicateHandle(IntPtr hSourceProcessHandle, IntPtr hSourceHandle, IntPtr hTargetProcessHandle, out IntPtr lpTargetHandle, uint dwDesiredAccess, bool bInheritHandle, uint dwOptions);

    [DllImport("kernel32.dll")]
    static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr CreateFile(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CreateProcess(
        string lpApplicationName, string lpCommandLine,
        IntPtr lpProcessAttributes, IntPtr lpThreadAttributes,
        bool bInheritHandles, uint dwCreationFlags,
        IntPtr lpEnvironment, string lpCurrentDirectory,
        ref STARTUPINFO lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr hObject);

    const uint INFINITE = 0xFFFFFFFF;

    static bool logEnabled;
    static string logPath;

    static void Log(string msg)
    {
        if (!logEnabled) return;
        try
        {
            File.AppendAllText(logPath, string.Format("[{0:yyyy-MM-dd HH:mm:ss}] {1}\r\n", DateTime.Now, msg));
        }
        catch { }
    }

    static void LogError(string msg)
    {
        Log(msg);
        try
        {
            Console.Error.WriteLine(msg);
        }
        catch { }
    }

    static string GetRawArgs()
    {
        string cmd = Environment.CommandLine.TrimStart();
        if (cmd.StartsWith("\""))
        {
            int end = cmd.IndexOf('"', 1);
            return end >= 0 ? cmd.Substring(end + 1).TrimStart() : "";
        }
        int space = cmd.IndexOf(' ');
        return space >= 0 ? cmd.Substring(space + 1).TrimStart() : "";
    }

    static int SendCtrlC(int targetPid)
    {
        FreeConsole();
        if (!AttachConsole(targetPid))
            return Marshal.GetLastWin32Error();

        SetConsoleCtrlHandler(IntPtr.Zero, true);
        bool sent = GenerateConsoleCtrlEvent(CTRL_C_EVENT, 0);
        int err = sent ? 0 : Marshal.GetLastWin32Error();
        FreeConsole();
        return err;
    }

    // AMP may pass the whole argument string to the wrapper as one quoted argument
    // (e.g. "\" Vein -Port=7777 ...\""). Unwrap it so switches such as -stdout reach
    // the server as real arguments, and drop any leading empty quoted token.
    static string NormalizeForwardArgs(string raw)
    {
        string s = raw.Trim();
        bool changed = true;
        while (changed && s.Length > 0)
        {
            changed = false;

            if (s.Length >= 2 && s[0] == '"' && s[s.Length - 1] == '"' && HasNoInnerQuotes(s))
            {
                s = s.Substring(1, s.Length - 2).Trim();
                changed = true;
            }
            else if (s.StartsWith("\"\"") && (s.Length == 2 || char.IsWhiteSpace(s[2])))
            {
                s = s.Substring(2).TrimStart();
                changed = true;
            }
        }
        return s;
    }

    static bool HasNoInnerQuotes(string s)
    {
        for (int i = 1; i < s.Length - 1; i++)
        {
            if (s[i] == '"') return false;
        }
        return true;
    }

    static bool IsUsableHandle(IntPtr h)
    {
        return h != IntPtr.Zero && h != new IntPtr(-1);
    }

    // Returns a handle that a child process may inherit, duplicating the source handle
    // if it was not created as inheritable. duplicateCreated reports whether the caller
    // must close the returned handle after CreateProcess.
    static IntPtr MakeInheritable(IntPtr h, out bool duplicateCreated)
    {
        duplicateCreated = false;
        if (!IsUsableHandle(h))
            return IntPtr.Zero;

        uint flags;
        if (GetHandleInformation(h, out flags) && (flags & HANDLE_FLAG_INHERIT) != 0)
            return h;

        IntPtr duplicate;
        if (!DuplicateHandle(GetCurrentProcess(), h, GetCurrentProcess(), out duplicate, 0, true, DUPLICATE_SAME_ACCESS))
            return IntPtr.Zero;

        duplicateCreated = true;
        return duplicate;
    }

    static int Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--ctrlc")
        {
            int targetPid;
            if (!int.TryParse(args[1], out targetPid)) return 1;
            return SendCtrlC(targetPid);
        }

        string baseDir = AppDomain.CurrentDomain.BaseDirectory;
        logPath = Path.Combine(baseDir, "VeinServerWrapper.log");

        string envLog = Environment.GetEnvironmentVariable("VEIN_WRAPPER_LOG");
        bool hasLogFlag = Regex.IsMatch(GetRawArgs(), @"(?i)(^|\s)--wrapper-log(?=\s|""|$)");
        logEnabled = hasLogFlag || string.Equals(envLog, "1", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(envLog, "true", StringComparison.OrdinalIgnoreCase);

        string forwardArgs = NormalizeForwardArgs(Regex.Replace(GetRawArgs(), @"(?i)(^|\s)--wrapper-log(?=\s|""|$)", " "));

        // Capture the handles AMP gave us before detaching from any inherited console.
        // Console handles become invalid once the console is detached, so only real
        // pipe/file handles are passed on to the server.
        IntPtr hStdin = GetStdHandle(STD_INPUT_HANDLE);
        IntPtr hStdout = GetStdHandle(STD_OUTPUT_HANDLE);
        IntPtr hStderr = GetStdHandle(STD_ERROR_HANDLE);

        uint consoleMode;
        if (IsUsableHandle(hStdin) && GetConsoleMode(hStdin, out consoleMode)) hStdin = IntPtr.Zero;
        if (IsUsableHandle(hStdout) && GetConsoleMode(hStdout, out consoleMode)) hStdout = IntPtr.Zero;
        if (IsUsableHandle(hStderr) && GetConsoleMode(hStderr, out consoleMode)) hStderr = IntPtr.Zero;

        StreamReader ampIn = null;
        if (IsUsableHandle(hStdin))
        {
            try
            {
                ampIn = new StreamReader(new FileStream(new SafeFileHandle(hStdin, false), FileAccess.Read), Encoding.UTF8);
            }
            catch (Exception ex)
            {
                Log("Could not open stdin: " + ex.Message);
            }
        }

        FreeConsole();

        string exePath = Path.Combine(baseDir, "VeinServer-Win64-Test.exe");
        string workDir = Path.GetFullPath(Path.Combine(baseDir, @"..\..\.."));

        if (!File.Exists(exePath))
        {
            LogError("ERROR: VeinServer-Win64-Test.exe not found at " + exePath);
            return 1;
        }

        Log("Starting VeinServer-Win64-Test.exe | Args=" + forwardArgs);

        // Relay the server's stdout/stderr to AMP's console. The child gets a console of
        // its own for CTRL_C_EVENT delivery, with a NUL device as stdin because AMP's
        // stdin belongs to this wrapper's stop watcher.
        bool outDup, errDup;
        IntPtr childOut = MakeInheritable(hStdout, out outDup);
        IntPtr childErr = MakeInheritable(hStderr, out errDup);
        IntPtr childIn = IntPtr.Zero;

        STARTUPINFO si = new STARTUPINFO();
        si.cb = Marshal.SizeOf(typeof(STARTUPINFO));
        bool inheritHandles = false;

        if (IsUsableHandle(childOut) || IsUsableHandle(childErr))
        {
            IntPtr nul = CreateFile("NUL", GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (IsUsableHandle(nul))
            {
                bool nulDup;
                childIn = MakeInheritable(nul, out nulDup);
                CloseHandle(nul);
            }

            si.dwFlags = STARTF_USESTDHANDLES;
            si.hStdInput = childIn;
            si.hStdOutput = childOut;
            si.hStdError = childErr;
            inheritHandles = true;
        }

        PROCESS_INFORMATION pi;
        string fullCmd = string.IsNullOrEmpty(forwardArgs)
            ? "\"" + exePath + "\""
            : "\"" + exePath + "\" " + forwardArgs;

        bool created = CreateProcess(null, fullCmd, IntPtr.Zero, IntPtr.Zero, inheritHandles,
            0, IntPtr.Zero, workDir, ref si, out pi);

        // The child has its own copies now, so close any handles we opened for it.
        if (outDup && IsUsableHandle(childOut)) CloseHandle(childOut);
        if (errDup && IsUsableHandle(childErr)) CloseHandle(childErr);
        if (IsUsableHandle(childIn)) CloseHandle(childIn);

        if (!created)
        {
            LogError("ERROR: CreateProcess failed. Win32 Error=" + Marshal.GetLastWin32Error());
            return 1;
        }

        Log("Started VeinServer-Win64-Test.exe PID=" + pi.dwProcessId);
        CloseHandle(pi.hThread);

        string selfExe = Process.GetCurrentProcess().MainModule.FileName;

        if (ampIn != null)
        {
            Task.Run(() =>
            {
                try
                {
                    string line;
                    while ((line = ampIn.ReadLine()) != null)
                    {
                        if (line.Trim().Equals("stop", StringComparison.OrdinalIgnoreCase))
                        {
                            Log("Received stop; sending CTRL_C_EVENT to PID=" + pi.dwProcessId);
                            using (Process helper = Process.Start(new ProcessStartInfo(selfExe, "--ctrlc " + pi.dwProcessId)
                            {
                                UseShellExecute = false,
                                CreateNoWindow = true
                            }))
                            {
                                if (helper.WaitForExit(5000))
                                    Log("CTRL_C_EVENT helper exited with code " + helper.ExitCode);
                                else
                                    Log("CTRL_C_EVENT helper did not exit within 5 seconds");
                            }
                            break;
                        }

                        Log("Ignoring console input: " + line);
                    }
                }
                catch (Exception ex)
                {
                    Log("Stdin watcher exception: " + ex);
                }
            });
        }

        WaitForSingleObject(pi.hProcess, INFINITE);
        uint exitCode;
        GetExitCodeProcess(pi.hProcess, out exitCode);
        Log("VeinServer-Win64-Test.exe exited with code " + exitCode);
        CloseHandle(pi.hProcess);
        return (int)exitCode;
    }
}
