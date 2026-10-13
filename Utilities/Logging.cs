global using static BookNotifier.Utilities.Logging;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace BookNotifier.Utilities
{
	public static class Logging
	{
		private static readonly Lock LogLock = new();
		private const int RetainDays = 3;
		private static string LogDir => Path.Combine(AppContext.BaseDirectory, "data");
		private static string _lastCleanupDate = "";

		// One file per UTC day (log-yyyy-MM-dd.txt); cleanup runs on the first write of each new day.
		private static string LogFilePath => Path.Combine(LogDir, $"log-{DateTime.UtcNow:yyyy-MM-dd}.txt");

		private static void CleanOldLogs()
		{
			string today = DateTime.UtcNow.ToString("yyyy-MM-dd");
			if (_lastCleanupDate == today) return;
			_lastCleanupDate = today;

			// File names sort chronologically, so keep the newest RetainDays and delete the rest.
			foreach (string old in Directory.GetFiles(LogDir, "log-*.txt").OrderDescending().Skip(RetainDays))
				File.Delete(old);
		}

		public static void Log(string message, [CallerMemberName] string caller = "", [CallerFilePath] string filePath = "")
		{
			lock (LogLock)
			{
				try
				{
					string fileName = Path.GetFileName(filePath);
					string data = $"[{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}] [{fileName}.{caller}] {message}";
					Console.WriteLine(data);
					Debug.WriteLine(data);
					CleanOldLogs();
					File.AppendAllText(LogFilePath, data + "\n");
				}
				catch{/**/}
			}
		}

		public static void LogError(string message, [CallerMemberName] string caller = "", [CallerFilePath] string filePath = "") => Log($"[ERROR] {message}", caller, filePath);
	}
}
