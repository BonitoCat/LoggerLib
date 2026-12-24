using System.Runtime.InteropServices;
using System.Text;
using FileLib;

namespace LoggerLib;

public static class Logger
{
    [DllImport("libc", SetLastError = true)]
    private static extern int chmod(string pathname, uint mode);
        
    [DllImport("libc", SetLastError = true)]
    private static extern int chown(string path, uint owner, uint group);
    
    /// <summary>
    /// If false, the logger will not be logging any information.
    /// Log files will also not be created while this is false.
    /// </summary>
    public static bool ShouldLog = true;
    
    /// <summary>
    /// The amount of logs to keep before deleting the oldest.
    /// If -1, no logs will be deleted.
    /// </summary>
    public static int KeepLogs { get; set; } = -1;

    /// <summary>
    /// The directory to save the logs in.
    /// </summary>
    public static string? LogDir { get; set; }

    /// <summary>
    /// If false, all incoming debug logs will be ignored.
    /// </summary>
    public static bool LogDebug { get; set; } = true;
    
    /// <summary>
    /// The logger will only log calls higher or equal to the set value. This excludes debug, see <see cref="LogDebug"/>.
    /// </summary>
    public static LogLevel LogLevel { get; set; } = LogLevel.Info;
    
    /// <summary>
    /// If false, first chance exceptions will not be logged. Set this if the logger is flooded with exceptions.
    /// </summary>
    public static bool LogFirstChance { get; set; } = true;

    /// <summary>
    /// If true, opens a terminal and prints all the logs live into it.
    /// </summary>
    public static bool LogToTerminal { get; set; }

    /// <summary>
    /// Returns text to put in front of a line (e.g. the ID of the running job), or null for none.
    /// Called on the thread that logs, so it can read an <see cref="AsyncLocal{T}"/>. Must not log or throw.
    /// </summary>
    public static Func<string?>? LinePrefix { get; set; }

    /// <summary>
    /// If greater than 0, a new file is started before a line would make the current one larger than this.
    /// </summary>
    public static long MaxFileBytes { get; set; }

    /// <summary>
    /// If true, a new file is started with the first line of a new day.
    /// </summary>
    public static bool RotateDaily { get; set; }

    /// <summary>
    /// If true, log files created afterwards are only accessible for their owner (Linux and macOS).
    /// </summary>
    public static bool OwnerOnly { get; set; }

    /// <summary>
    /// The file that is currently written to, or null if none has been created.
    /// </summary>
    public static string? CurrentFilePath { get; private set; }

    public static bool HasFileBeenCreated { get; private set; }
    
    private static readonly SemaphoreSlim Semaphore = new(1, 1);
    private static readonly List<KeyValuePair<string, string>> HeaderInfo = [];
    private static readonly AsyncLocal<bool> IsWriting = new();
    private static FileStream? _stream;
    private static DateTime _fileDate;

    static Logger()
    {
        Initialize();
    }
    
    private static void Initialize()
    {
        AppDomain.CurrentDomain.ProcessExit += OnExit;
        AppDomain.CurrentDomain.UnhandledException += (sender, e) =>
        {
            try
            {
                if (!HasFileBeenCreated)
                {
                    return;
                }
                
                LogE($"Unhandled exception: {e.ExceptionObject}").GetAwaiter().GetResult();
            }
            catch (InvalidOperationException) { }
            
            if (e.IsTerminating)
            {
                if (!HasFileBeenCreated)
                {
                    return;
                }

                OnExit(sender, EventArgs.Empty);
            }
        };

        AppDomain.CurrentDomain.FirstChanceException += (_, e) =>
        {
            // An exception of the logger itself (e.g. disk full) would cause the next one, without end.
            if (!LogFirstChance || IsWriting.Value)
            {
                return;
            }
            
            try
            {
                if (!HasFileBeenCreated)
                {
                    return;
                }

                LogE($"First chance: {e.Exception}");
            }
            catch (InvalidOperationException) { }
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            try
            {
                if (!HasFileBeenCreated)
                {
                    return;
                }

                LogE($"Unobserved task exception: {e.Exception}");
            }
            catch (InvalidOperationException) { }
            
            e.SetObserved();
        };
    }

    /// <summary>
    /// Adds a line "<paramref name="key"/>: <paramref name="value"/>" to the header of log files created afterwards,
    /// below the default information (e.g. the app name or version).
    /// </summary>
    public static void AddHeaderInfo(string key, string value)
    {
        lock (HeaderInfo)
        {
            HeaderInfo.Add(new KeyValuePair<string, string>(key, value));
        }
    }

    /// <summary>
    /// Removes all lines added with <see cref="AddHeaderInfo"/>.
    /// </summary>
    public static void ClearHeaderInfo()
    {
        lock (HeaderInfo)
        {
            HeaderInfo.Clear();
        }
    }

    public static void CreateFile()
    {
        CreateFileAsync().GetAwaiter().GetResult();
    }
    
    public static async Task CreateFileAsync()
    {
        if (!ShouldLog)
        {
            return;
        }
        
        if (LogDir == null)
        {
            throw new NullReferenceException("LogDir has not been set");
        }

        await Semaphore.WaitAsync().ConfigureAwait(false);
        IsWriting.Value = true;
        try
        {
            await OpenNewFileAsync(LogDir).ConfigureAwait(false);
        }
        catch { }
        finally
        {
            IsWriting.Value = false;
            Semaphore.Release();
        }
    }

    // Must be called while holding the semaphore. The previous file stays in use until the new one is open, so
    // a failure never leaves the logger without a file.
    private static async Task OpenNewFileAsync(string logDir)
    {
        Directory.CreateDirectory(logDir);

        DateTime now = DateTime.Now;
        FileStream stream = CreateNextFile(logDir, now.ToString("yyyy-MM-dd"), out string filePath);
        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux) || RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                SetPermissions(filePath);
            }

            string info = BuildHeader(now);
            byte[] buffer = Encoding.UTF8.GetBytes(info);
            await stream.WriteAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);

            if (LogToTerminal)
            {
                await Console.Out.WriteAsync(info).ConfigureAwait(false);
            }
        }
        catch
        {
            stream.Dispose();
            throw;
        }

        FileStream? previous = _stream;
        _stream = stream;
        _fileDate = now.Date;
        CurrentFilePath = filePath;
        HasFileBeenCreated = true;
        previous?.Dispose();

        DeleteOldFiles(logDir, filePath);
    }

    // CreateNew fails if another process took the name in the meantime, so two processes never share a file.
    private static FileStream CreateNextFile(string logDir, string date, out string filePath)
    {
        int index = -1;
        foreach (string? name in Directory.GetFiles(logDir, $"{date}*.log").Select(Path.GetFileNameWithoutExtension))
        {
            if (name == date)
            {
                index = Math.Max(index, 0);
            }
            else if (name != null && name.StartsWith(date + "-") && int.TryParse(name.Substring(date.Length + 1), out int used))
            {
                index = Math.Max(index, used);
            }
        }

        while (true)
        {
            index++;
            filePath = Path.Combine(logDir, index == 0 ? $"{date}.log" : $"{date}-{index}.log");
            try
            {
                return new FileStream(filePath, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, useAsync: true);
            }
            catch (IOException) when (File.Exists(filePath)) { }
        }
    }

    private static void SetPermissions(string filePath)
    {
        UnixFileModes mode = UnixFileModes.UserRW;
        if (!OwnerOnly)
        {
            mode |= UnixFileModes.GroupRead | UnixFileModes.OtherRead;
        }
        chmod(filePath, (uint) mode);

        string? sudoUidStr = Environment.GetEnvironmentVariable("SUDO_UID");
        string? sudoGidStr = Environment.GetEnvironmentVariable("SUDO_GID");

        if (!OwnerOnly && sudoUidStr != null && sudoGidStr != null &&
            uint.TryParse(sudoUidStr, out uint uid) &&
            uint.TryParse(sudoGidStr, out uint gid))
        {
            chown(filePath, uid, gid);
        }
    }

    private static string BuildHeader(DateTime now)
    {
        string headerInfo;
        lock (HeaderInfo)
        {
            headerInfo = HeaderInfo.Count == 0
                ? string.Empty
                : "\n\n" + string.Join("\n", HeaderInfo.Select(entry => $"{entry.Key}: {entry.Value}"));
        }

        return
            $"""
             ----------

             Machine: {Environment.MachineName}
             OS: {RuntimeInformation.OSDescription}
             OS Architecture: {RuntimeInformation.OSArchitecture}
             Process Architecture: {RuntimeInformation.ProcessArchitecture}
             Runtime: {RuntimeInformation.FrameworkDescription}
             CPU Cores: {Environment.ProcessorCount}
             
             Creation Time: {now.ToString("HH:mm:ss")}
             Log Level: {LogLevel}{headerInfo}

             ----------

             
             """;
    }

    private static void DeleteOldFiles(string logDir, string currentFile)
    {
        if (KeepLogs == -1)
        {
            return;
        }

        List<string> older = Directory.GetFiles(logDir, "*.log")
            .Where(path => path != currentFile)
            .OrderBy(File.GetCreationTime)
            .ToList();
        foreach (string path in older.Take(Math.Max(0, older.Count + 1 - Math.Max(1, KeepLogs))))
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    private static bool NeedsNewFile(int nextLineBytes)
    {
        return RotateDaily && DateTime.Now.Date != _fileDate
            || MaxFileBytes > 0 && _stream!.Length > 0 && _stream.Length + nextLineBytes > MaxFileBytes;
    }

    public static async Task Log(LogLevel level, string text)
    {
        if (!ShouldLog)
        {
            return;
        }

        if (level != LogLevel.Debug && level < LogLevel)
        {
            return;
        }
        
        if (level == LogLevel.Debug && !LogDebug)
        {
            return;
        }
        
        if (_stream == null)
        {
            throw new InvalidOperationException("File has not been created");
        }
        
        string? prefix = LinePrefix?.Invoke();
        if (!string.IsNullOrEmpty(prefix))
        {
            text = $"{prefix} {text}";
        }

        await Semaphore.WaitAsync().ConfigureAwait(false);
        IsWriting.Value = true;
        
        try
        {
            byte[] buffer = BuildOutput(level, text);
            if (LogDir != null && NeedsNewFile(buffer.Length))
            {
                try
                {
                    await OpenNewFileAsync(LogDir).ConfigureAwait(false);
                }
                catch { } // Keep writing to the current file.
            }

            await _stream.WriteAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
            await _stream.FlushAsync().ConfigureAwait(false);
            
            if (LogToTerminal)
            {
                await Console.Out.WriteLineAsync(BuildTerminalOutput(level, text)).ConfigureAwait(false);
            }
        }
        catch { }
        finally
        {
            IsWriting.Value = false;
            Semaphore.Release();
        }
    }
    
    public static Task LogD(string text)
        => Log(LogLevel.Debug, text);
    
    public static Task LogI(string text)
        => Log(LogLevel.Info, text);

    public static Task LogW(string text)
        => Log(LogLevel.Warning, text);

    public static Task LogE(string text)
        => Log(LogLevel.Error, text);
    
    public static Task LogS(string text)
        => Log(LogLevel.System, text);

    private static byte[] BuildOutput(LogLevel level, string text)
    {
        return Encoding.UTF8.GetBytes($"[{DateTime.Now.ToString("HH:mm:ss")}] [{level}] --- {text}\n");
    }

    private static string BuildTerminalOutput(LogLevel level, string text)
    {
        string colorAnsi = level switch
        {
            LogLevel.Debug => LogColor.DebugAnsi,
            LogLevel.Info => LogColor.InfoAnsi,
            LogLevel.Warning => LogColor.WarningAnsi,
            LogLevel.Error => LogColor.ErrorAnsi,
            LogLevel.System => LogColor.SystemAnsi,
            _ => LogColor.ResetAnsi,
        };
        
        return $"[{DateTime.Now.ToString("HH:mm:ss")}] [{colorAnsi}{level}{LogColor.ResetAnsi}] --- {text}";
    }

    // OnExit and the unhandled-exception handler wait synchronously for a log write. Every await in this class
    // uses ConfigureAwait(false) so a write started on a UI thread never needs that thread to finish, which
    // would deadlock when the process exits from it.
    private static void OnExit(object? sender, EventArgs e)
    {
        try
        {
            if (!HasFileBeenCreated)
            {
                return;
            }

            LogI("Process exiting...").GetAwaiter().GetResult();
        }
        catch (InvalidOperationException) { }
    }
}