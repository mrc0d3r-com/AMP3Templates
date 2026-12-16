// MiscreatedServerWrapper.cs
// Wraps MiscreatedServer.exe for headless Windows service managers (e.g. AMP 3).
// Reads "stop" from stdin and sends the clean shutdown command "do_shutdown 60" to the
// server's built-in HTTP RCON (XML-RPC on 127.0.0.1, game port + 4) so the server
// announces the shutdown to players, kicks them, saves and exits with code 0.
//
// The Miscreated RCON listener allows only one connection and keeps an authentication
// state machine per TCP connection: challenge -> authenticate <md5(challenge:password)>
// -> command. All requests must therefore be sent on the same keep-alive connection,
// which this wrapper does with a raw TCP socket.
//
// The RCON password is read from "http_password" in hosting.cfg (the server directory,
// one level above Bin64_dedicated) and the RCON port is derived from -sv_port (port + 4).
//
// Compile (built-in .NET 4.x compiler):
//   C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /out:MiscreatedServerWrapper.exe MiscreatedServerWrapper.cs
//
// Optional debug logging (disabled by default):
//   Set environment variable MISCREATED_WRAPPER_LOG=1 (or "true"), or pass --wrapper-log.

using System;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

class MiscreatedServerWrapper
{
    const int STD_INPUT_HANDLE = -10;

    // do_shutdown accepts 45-600 seconds (default 60). 60 is the server's default countdown.
    const int ShutdownCountdownSeconds = 60;
    // The server may still be loading its level when stop is requested; keep retrying
    // the RCON handshake (the HTTP listener only answers once the main thread is free).
    const int ShutdownAttemptWindowSeconds = 60;
    const int ShutdownRetryDelayMs = 5000;
    const int SocketTimeoutMs = 5000;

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

    // AMP may pass the whole argument string to the wrapper as one quoted argument.
    // Unwrap it so switches such as -sv_port reach the server as real arguments,
    // and drop any leading empty quoted token.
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

    static string Shorten(string s)
    {
        if (s == null) return "(null)";
        s = s.Replace("\r", " ").Replace("\n", " ");
        return s.Length <= 200 ? s : s.Substring(0, 200) + "...";
    }

    static string ExtractXmlString(string xml)
    {
        Match m = Regex.Match(xml, "<string>(.*?)</string>", RegexOptions.Singleline);
        return m.Success ? m.Groups[1].Value : null;
    }

    static string Md5Hex(string text)
    {
        using (MD5 md5 = MD5.Create())
        {
            byte[] hash = md5.ComputeHash(Encoding.UTF8.GetBytes(text));
            StringBuilder sb = new StringBuilder(hash.Length * 2);
            for (int i = 0; i < hash.Length; i++) sb.Append(hash[i].ToString("x2"));
            return sb.ToString();
        }
    }

    // Reads the RCON password from hosting.cfg (http_password="...").
    static string ReadRconPassword(string hostingCfgPath)
    {
        try
        {
            if (!File.Exists(hostingCfgPath)) return "";
            string found = "";
            foreach (string raw in File.ReadAllLines(hostingCfgPath))
            {
                string line = raw.Trim();
                if (line.StartsWith("#") || line.StartsWith("--")) continue;
                Match m = Regex.Match(line, @"^http_password\s*=\s*(.*)$", RegexOptions.IgnoreCase);
                if (!m.Success) continue;
                string value = m.Groups[1].Value.Trim();
                if (value.Length >= 2 && value[0] == '"' && value[value.Length - 1] == '"')
                    value = value.Substring(1, value.Length - 2);
                found = value;
            }
            return found;
        }
        catch (Exception ex)
        {
            Log("Could not read hosting.cfg: " + ex.Message);
            return "";
        }
    }

    // Sends one XML-RPC POST on an already-open keep-alive connection and returns the
    // response body (Content-Length framed).
    static string SendRpcRequest(NetworkStream stream, string body)
    {
        byte[] bodyBytes = Encoding.ASCII.GetBytes(body);
        string header = "POST /rpc2 HTTP/1.1\r\n" +
                        "Host: 127.0.0.1\r\n" +
                        "Content-Type: text/xml\r\n" +
                        "Content-Length: " + bodyBytes.Length + "\r\n" +
                        "Connection: keep-alive\r\n\r\n";
        byte[] headerBytes = Encoding.ASCII.GetBytes(header);
        stream.Write(headerBytes, 0, headerBytes.Length);
        stream.Write(bodyBytes, 0, bodyBytes.Length);
        stream.Flush();

        MemoryStream headerBuf = new MemoryStream();
        byte[] tail = new byte[4];
        int tailLen = 0;
        while (true)
        {
            int b = stream.ReadByte();
            if (b < 0) throw new IOException("Connection closed while reading HTTP response headers");
            headerBuf.WriteByte((byte)b);
            if (tailLen < 4) tail[tailLen++] = (byte)b;
            else
            {
                tail[0] = tail[1];
                tail[1] = tail[2];
                tail[2] = tail[3];
                tail[3] = (byte)b;
            }
            if (tailLen == 4 && tail[0] == 13 && tail[1] == 10 && tail[2] == 13 && tail[3] == 10) break;
        }

        string headerText = Encoding.ASCII.GetString(headerBuf.ToArray());
        Match cl = Regex.Match(headerText, @"Content-Length:\s*(\d+)", RegexOptions.IgnoreCase);
        int contentLength = cl.Success ? int.Parse(cl.Groups[1].Value) : 0;
        byte[] respBody = new byte[contentLength];
        int read = 0;
        while (read < contentLength)
        {
            int n = stream.Read(respBody, read, contentLength - read);
            if (n <= 0) throw new IOException("Connection closed while reading HTTP response body");
            read += n;
        }
        return Encoding.ASCII.GetString(respBody);
    }

    // Runs the full RCON handshake (challenge -> authenticate -> do_shutdown) on a single
    // keep-alive connection to the server's HTTP RCON listener.
    static bool TrySendShutdown(int rconPort, string hostingCfgPath, out string error)
    {
        error = "";
        TcpClient client = new TcpClient();
        try
        {
            IAsyncResult ar = client.BeginConnect("127.0.0.1", rconPort, null, null);
            if (!ar.AsyncWaitHandle.WaitOne(SocketTimeoutMs))
            {
                error = "connect to 127.0.0.1:" + rconPort + " timed out";
                return false;
            }
            client.EndConnect(ar);

            using (NetworkStream stream = client.GetStream())
            {
                stream.ReadTimeout = SocketTimeoutMs;
                stream.WriteTimeout = SocketTimeoutMs;

                string challengeResp = SendRpcRequest(stream,
                    "<methodCall><methodName>challenge</methodName><params></params></methodCall>");
                string challenge = ExtractXmlString(challengeResp);
                if (string.IsNullOrEmpty(challenge))
                {
                    error = "unexpected challenge response: " + Shorten(challengeResp);
                    return false;
                }

                string password = ReadRconPassword(hostingCfgPath);
                string digest = Md5Hex(challenge + ":" + password);

                string authResp = SendRpcRequest(stream,
                    "<methodCall><methodName>authenticate</methodName><params><param><value><string>" + digest +
                    "</string></value></param></params></methodCall>");
                string authResult = ExtractXmlString(authResp);
                if (authResult != "authorized")
                {
                    error = "RCON authentication failed (check http_password and +http_startserver): " + Shorten(authResp);
                    return false;
                }

                string shutdownResp = SendRpcRequest(stream,
                    "<methodCall><methodName>do_shutdown</methodName><params><param><value><string>" +
                    ShutdownCountdownSeconds + "</string></value></param></params></methodCall>");
                // The server replies with an empty string when the command is accepted.
                if (shutdownResp == null)
                {
                    error = "no response to do_shutdown";
                    return false;
                }
                return true;
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            try { client.Close(); } catch { }
        }
    }

    static int Main(string[] args)
    {
        string baseDir = AppDomain.CurrentDomain.BaseDirectory;
        logPath = Path.Combine(baseDir, "MiscreatedServerWrapper.log");

        string envLog = Environment.GetEnvironmentVariable("MISCREATED_WRAPPER_LOG");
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

        string exePath = Path.Combine(baseDir, "MiscreatedServer.exe");
        string workDir = Path.GetFullPath(Path.Combine(baseDir, ".."));
        string hostingCfgPath = Path.Combine(workDir, "hosting.cfg");

        if (!File.Exists(exePath))
        {
            Log("ERROR: MiscreatedServer.exe not found at " + exePath);
            return 1;
        }

        int svPort = 64090;
        Match portMatch = Regex.Match(forwardArgs, @"(?i)-sv_port\s+(\d+)");
        if (portMatch.Success) int.TryParse(portMatch.Groups[1].Value, out svPort);
        int rconPort = svPort + 4;

        Log("Starting MiscreatedServer.exe | Args=" + forwardArgs + " | RCONPort=" + rconPort);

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

        Log("Started MiscreatedServer.exe PID=" + pi.dwProcessId);
        CloseHandle(pi.hThread);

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
                            Log("Received stop; sending RCON do_shutdown " + ShutdownCountdownSeconds +
                                " to 127.0.0.1:" + rconPort);
                            DateTime deadline = DateTime.UtcNow.AddSeconds(ShutdownAttemptWindowSeconds);
                            bool sent = false;
                            while (!sent)
                            {
                                string error;
                                if (TrySendShutdown(rconPort, hostingCfgPath, out error))
                                {
                                    sent = true;
                                    Log("RCON do_shutdown accepted; waiting for the server to exit");
                                }
                                else
                                {
                                    Log("RCON shutdown attempt failed: " + error);
                                    if (DateTime.UtcNow.AddMilliseconds(ShutdownRetryDelayMs) >= deadline)
                                    {
                                        Log("ERROR: could not send RCON shutdown command; server left for AMP to stop");
                                        break;
                                    }
                                    Thread.Sleep(ShutdownRetryDelayMs);
                                }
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
        Log("MiscreatedServer.exe exited with code " + exitCode);
        CloseHandle(pi.hProcess);
        return (int)exitCode;
    }
}
