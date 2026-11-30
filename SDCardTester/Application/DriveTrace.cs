using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace DjSoft.Tools.SDCardTester
{
    /// <summary>
    /// Diagnostický log přístupu k diskům: LocalAppData\DjSoft\SDCardTester\DriveTrace.log.
    /// Zapisují se jen výjimečné události: zprávy o připojení / odpojení disků a pomalé či neodpovídající dotazy na disky (viz <see cref="Workers.DriveSnapshot"/>).
    /// Každý řádek se zapisuje do souboru okamžitě (otevřít - připsat - zavřít), takže poslední řádek přežije i násilné ukončení procesu.
    /// Řádek: čas s milisekundami, [ID threadu], text.
    /// </summary>
    internal static class DriveTrace
    {
        #region Zápis
        /// <summary>
        /// Zapíše jeden řádek do logu
        /// </summary>
        /// <param name="text"></param>
        internal static void Write(string text)
        {
            try
            {
                string line = $"{DateTime.Now:HH:mm:ss.fff} [{Thread.CurrentThread.ManagedThreadId,2}] {text}{Environment.NewLine}";
                lock (__Lock)
                {
                    if (!__Started) _Start();
                    File.AppendAllText(__FileName, line, Encoding.UTF8);
                }
            }
            catch { }                                                      // Log nesmí nikdy shodit aplikaci
        }
        /// <summary>
        /// Provede dodanou akci <paramref name="func"/> (dotaz na disk) a zapíše její START, END s výsledkem a dobou, anebo chybu.
        /// Výjimku po zapsání předá dál beze změny.
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <param name="drive">Jméno disku, např. "M:\"</param>
        /// <param name="operation">Název operace, např. "IsReady"</param>
        /// <param name="func">Vlastní dotaz</param>
        /// <returns></returns>
        internal static T Call<T>(string drive, string operation, Func<T> func)
        {
            string prefix = $"{drive} {operation}";
            Write($"{prefix} START");
            var stopwatch = Stopwatch.StartNew();
            try
            {
                T result = func();
                Write($"{prefix} END = {_FormatValue(result)} ({stopwatch.ElapsedMilliseconds:N0} ms)");
                return result;
            }
            catch (Exception ex)
            {
                Write($"{prefix} ERROR {ex.GetType().Name}: {ex.Message} ({stopwatch.ElapsedMilliseconds:N0} ms)");
                throw;
            }
        }
        /// <summary>
        /// Textová podoba výsledku do logu; pole zapíše jako počet prvků
        /// </summary>
        /// <param name="value"></param>
        /// <returns></returns>
        private static string _FormatValue(object value)
        {
            if (value is null) return "null";
            if (value is Array array) return $"[{array.Length} prvků]";
            if (value is string text) return $"'{text}'";
            return value.ToString();
        }
        #endregion
        #region Soubor
        /// <summary>
        /// Při prvním zápisu v tomto běhu: příliš velký log přejmenuje na .old a zapíše hlavičku běhu
        /// </summary>
        private static void _Start()
        {
            __Started = true;
            string path = Path.GetDirectoryName(__FileName);
            if (!Directory.Exists(path)) Directory.CreateDirectory(path);
            var fileInfo = new FileInfo(__FileName);
            if (fileInfo.Exists && fileInfo.Length > MaxFileLength)
            {
                string oldFile = Path.ChangeExtension(__FileName, ".old.log");
                if (File.Exists(oldFile)) File.Delete(oldFile);
                File.Move(__FileName, oldFile);
            }
            var process = Process.GetCurrentProcess();
            File.AppendAllText(__FileName, $"{Environment.NewLine}===== {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} Start aplikace, PID {process.Id}, verze {typeof(DriveTrace).Assembly.GetName().Version}{Environment.NewLine}", Encoding.UTF8);
        }
        /// <summary>
        /// Plné jméno souboru logu
        /// </summary>
        internal static string FileName { get { return __FileName; } }
        private static readonly string __FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DjSoft", "SDCardTester", "DriveTrace.log");
        /// <summary>
        /// Při startu aplikace se log větší než tato velikost přejmenuje na .old.log
        /// </summary>
        private const long MaxFileLength = 2L * 1024L * 1024L;
        private static readonly object __Lock = new object();
        private static bool __Started;
        #endregion
    }
}
