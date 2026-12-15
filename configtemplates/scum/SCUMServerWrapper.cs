// SCUMServerWrapper.cs
// Wraps SCUMServer.exe for headless Windows service managers (e.g. AMP 3).
// Reads "stop" from stdin and delivers a Win32 CTRL_C_EVENT to SCUMServer.exe's console
// so the server flushes its SQLite database (.db-wal / .db-shm) and exits cleanly.
//
// Compile (built-in .NET 4.x compiler):
//   C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /out:SCUMServerWrapper.exe SCUMServerWrapper.cs
//
// Optional debug logging (disabled by default):
//   Set environment variable SCUM_WRAPPER_LOG=1 (or "true"), or pass --wrapper-log.

using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

class SCUMServerWrapper
{
    const int STD_INPUT_HANDLE = -10;
    const uint CTRL_C_EVENT = 0;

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
    // (e.g. "\" SCUM -Port=7777 ...\""). Unwrap it so switches such as -Port reach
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

    static int Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--ctrlc")
        {
            int targetPid;
            if (!int.TryParse(args[1], out targetPid)) return 1;
            return SendCtrlC(targetPid);
        }

        string baseDir = AppDomain.CurrentDomain.BaseDirectory;
        logPath = Path.Combine(baseDir, "SCUMServerWrapper.log");

        string envLog = Environment.GetEnvironmentVariable("SCUM_WRAPPER_LOG");
        bool hasLogFlag = Regex.IsMatch(GetRawArgs(), @"(?i)(^|\s)--wrapper-log(?=\s|""|$)");
        logEnabled = hasLogFlag || string.Equals(envLog, "1", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(envLog, "true", StringComparison.OrdinalIgnoreCase);

        string forwardArgs = NormalizeForwardArgs(Regex.Replace(GetRawArgs(), @"(?i)(^|\s)--wrapper-log(?=\s|""|$)", " "));

        // Capture piped stdin before detaching any inherited console
        IntPtr hStdin = GetStdHandle(STD_INPUT_HANDLE);
        StreamReader ampIn = null;
        if (hStdin != IntPtr.Zero && hStdin != new IntPtr(-1))
            ampIn = new StreamReader(new FileStream(new SafeFileHandle(hStdin, false), FileAccess.Read), Encoding.UTF8);

        FreeConsole();

        string exePath = Path.Combine(baseDir, "SCUMServer.exe");
        string workDir = Path.GetFullPath(Path.Combine(baseDir, @"..\..\.."));

        if (!File.Exists(exePath))
        {
            Log("ERROR: SCUMServer.exe not found at " + exePath);
            return 1;
        }

        Log("Starting SCUMServer.exe | Args=" + forwardArgs);

        STARTUPINFO si = new STARTUPINFO();
        si.cb = Marshal.SizeOf(typeof(STARTUPINFO));

        PROCESS_INFORMATION pi;
        string fullCmd = string.IsNullOrEmpty(forwardArgs)
            ? "\"" + exePath + "\""
            : "\"" + exePath + "\" " + forwardArgs;

        if (!CreateProcess(null, fullCmd, IntPtr.Zero, IntPtr.Zero, false,
            0, IntPtr.Zero, workDir, ref si, out pi))
        {
            Log("ERROR: CreateProcess failed. Win32 Error=" + Marshal.GetLastWin32Error());
            return 1;
        }

        Log("Started SCUMServer.exe PID=" + pi.dwProcessId);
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
        Log("SCUMServer.exe exited with code " + exitCode);
        CloseHandle(pi.hProcess);
        return (int)exitCode;
    }
}
