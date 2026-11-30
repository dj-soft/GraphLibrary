using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DjSoft.Tools.SDCardTester.Workers
{
    /// <summary>
    /// Snímek vlastností jednoho disku, načtený hlídaně ve vlákně na pozadí s timeoutem.
    /// Důvod: u vadné karty může už <see cref="DriveInfo.IsReady"/> viset neomezeně dlouho (ověřeno: přes 4,5 minuty bez návratu),
    /// a dotaz v GUI threadu by zablokoval celou aplikaci (při startu se okno vůbec nezobrazí).
    /// <para/>
    /// Dotaz, který nestihne doběhnout do <see cref="QueryTimeoutMiliseconds"/>, se opustí (vlákno nelze zrušit) a disk má stav <see cref="SnapshotState.NotResponding"/>.
    /// Dokud opuštěný dotaz na disk visí, další dotazy na tentýž disk se nespouští (nehromadí se visící vlákna) a disk se rovnou hlásí jako neodpovídající;
    /// výjimkou je nové připojení zařízení na tomto písmenu (<see cref="ForgetPending(IEnumerable{string})"/>).
    /// Do diagnostického logu <see cref="DriveTrace"/> se zapisují jen pomalé a neodpovídající dotazy.
    /// </summary>
    internal class DriveSnapshot
    {
        #region Konstrukce a data
        /// <summary>
        /// Konstruktor, nic nenačítá
        /// </summary>
        /// <param name="drive"></param>
        private DriveSnapshot(DriveInfo drive)
        {
            Drive = drive;
            Name = drive.Name;
            State = SnapshotState.Querying;
            Created = DateTime.Now;
        }
        public override string ToString() { return $"{Name} {State}"; }
        /// <summary>
        /// Disk
        /// </summary>
        public DriveInfo Drive { get; private set; }
        /// <summary>
        /// Jméno disku, např. "H:\"
        /// </summary>
        public string Name { get; private set; }
        /// <summary>
        /// Stav snímku
        /// </summary>
        public SnapshotState State { get { return __State; } private set { __State = value; } }
        private volatile SnapshotState __State;
        /// <summary>
        /// Čas vytvoření snímku
        /// </summary>
        public DateTime Created { get; private set; }
        /// <summary>
        /// Typ disku; null = nezjištěn (dotaz visí už na zjištění typu)
        /// </summary>
        public DriveType? DriveType { get; private set; }
        public string VolumeLabel { get; private set; }
        public string DriveFormat { get; private set; }
        public long TotalSize { get; private set; }
        public long TotalFreeSpace { get; private set; }
        public long AvailableFreeSpace { get; private set; }
        /// <summary>
        /// Text chyby při stavu <see cref="SnapshotState.Error"/>
        /// </summary>
        public string ErrorText { get; private set; }
        /// <summary>
        /// Disk je připraven a všechny údaje jsou načteny
        /// </summary>
        public bool IsReady { get { return (State == SnapshotState.Ready); } }
        /// <summary>
        /// Disk neodpověděl včas (vadná karta)
        /// </summary>
        public bool IsNotResponding { get { return (State == SnapshotState.NotResponding); } }
        /// <summary>
        /// Stav snímku
        /// </summary>
        public enum SnapshotState
        {
            /// <summary>Dotaz právě běží</summary>
            Querying,
            /// <summary>Disk je připraven, údaje načteny</summary>
            Ready,
            /// <summary>Disk není připraven (např. prázdná čtečka)</summary>
            NotReady,
            /// <summary>Dotaz skončil chybou</summary>
            Error,
            /// <summary>Disk neodpověděl včas, dotaz byl opuštěn</summary>
            NotResponding
        }
        #endregion
        #region Načtení snímků
        /// <summary>
        /// Načte snímky všech disků v systému. Disky se dotazují paralelně, celé čekání trvá nejvýš <see cref="QueryTimeoutMiliseconds"/>.
        /// </summary>
        /// <returns></returns>
        public static DriveSnapshot[] GetAll()
        {
            DriveInfo[] drives;
            try { drives = DriveInfo.GetDrives(); }
            catch (Exception ex)
            {
                DriveTrace.Write($"GetDrives ERROR {ex.GetType().Name}: {ex.Message}");
                return new DriveSnapshot[0];
            }
            var queries = drives.Select(d => _StartQuery(d)).ToArray();
            var deadline = Stopwatch.StartNew();
            return queries.Select(q => _WaitQuery(q, deadline)).ToArray();
        }
        /// <summary>
        /// Načte snímek jednoho disku, čeká nejvýš <see cref="QueryTimeoutMiliseconds"/>.
        /// </summary>
        /// <param name="drive"></param>
        /// <returns></returns>
        public static DriveSnapshot Get(DriveInfo drive)
        {
            if (drive is null) return null;
            return _WaitQuery(_StartQuery(drive), Stopwatch.StartNew());
        }
        /// <summary>
        /// Provede libovolný dotaz na disk <paramref name="driveName"/> (např. výpis souborů) hlídaně ve vlákně na pozadí s timeoutem.
        /// Vrátí true = dotaz doběhl a <paramref name="result"/> je platný; false = disk neodpovídá (nebo dotaz na něj už visí), anebo dotaz skončil chybou.
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <param name="driveName"></param>
        /// <param name="operation">Název operace do logu</param>
        /// <param name="func"></param>
        /// <param name="result"></param>
        /// <returns></returns>
        public static bool TryRun<T>(string driveName, string operation, Func<T> func, out T result)
        {
            result = default(T);
            if (_IsPending(driveName, operation)) return false;

            var stopwatch = Stopwatch.StartNew();
            var task = Task.Factory.StartNew(func, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            bool done;
            try { done = task.Wait(QueryTimeoutMiliseconds); }
            catch (AggregateException) { done = true; }                    // Dotaz doběhl chybou: vyhodnotí se níže přes IsFaulted
            if (!done && !task.IsCompleted)
            {
                _AddPending(driveName, operation, task, stopwatch, null);
                return false;
            }
            if (task.IsFaulted)
            {
                var ex = task.Exception?.GetBaseException();
                DriveTrace.Write($"{driveName} {operation} ERROR {ex?.GetType().Name}: {ex?.Message} ({stopwatch.ElapsedMilliseconds:N0} ms)");
                return false;
            }
            _TraceIfSlow(driveName, operation, stopwatch);
            result = task.Result;
            return true;
        }
        /// <summary>
        /// Zapomene opuštěné (visící) dotazy na dané disky, aby se na ně mohl spustit dotaz nový.
        /// Volá se po připojení zařízení: na tomtéž písmenu může být nyní jiné (zdravé) médium.
        /// </summary>
        /// <param name="driveLetters">Písmena disků, např. "H"</param>
        public static void ForgetPending(IEnumerable<string> driveLetters)
        {
            if (driveLetters is null) return;
            lock (__Pending)
            {
                foreach (var letter in driveLetters)
                {
                    var keys = __Pending.Keys.Where(k => k.StartsWith(letter, StringComparison.OrdinalIgnoreCase)).ToArray();
                    foreach (var key in keys)
                    {
                        __Pending.Remove(key);
                        DriveTrace.Write($"{key} opuštěný dotaz zapomenut (nové připojení zařízení)");
                    }
                }
            }
        }
        /// <summary>
        /// Nejdelší doba čekání na odpověď disku
        /// </summary>
        public const int QueryTimeoutMiliseconds = 2000;
        /// <summary>
        /// Dotazy delší než tato doba se zapíšou do logu <see cref="DriveTrace"/>
        /// </summary>
        public const int SlowQueryMiliseconds = 500;
        #endregion
        #region Privátní: spuštění a čekání na dotaz, registr visících dotazů
        /// <summary>
        /// Data jednoho spuštěného dotazu
        /// </summary>
        private class QueryInfo
        {
            public DriveSnapshot Snapshot;
            public Task Task;
            public Stopwatch Stopwatch;
        }
        /// <summary>
        /// Spustí dotaz na disk ve vlákně na pozadí. Pokud na disk už visí dřívější dotaz, nový nespouští (<see cref="QueryInfo.Task"/> = null).
        /// </summary>
        /// <param name="drive"></param>
        /// <returns></returns>
        private static QueryInfo _StartQuery(DriveInfo drive)
        {
            var query = new QueryInfo() { Snapshot = new DriveSnapshot(drive), Stopwatch = Stopwatch.StartNew() };
            if (_IsPending(drive.Name, "Snapshot", query.Snapshot)) return query;
            var snapshot = query.Snapshot;
            query.Task = Task.Factory.StartNew(() => snapshot._Load(), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            return query;
        }
        /// <summary>
        /// Počká na dotaz nejvýše do uplynutí <see cref="QueryTimeoutMiliseconds"/> od <paramref name="deadline"/>; při nedoběhnutí jej zaregistruje jako visící.
        /// </summary>
        /// <param name="query"></param>
        /// <param name="deadline"></param>
        /// <returns></returns>
        private static DriveSnapshot _WaitQuery(QueryInfo query, Stopwatch deadline)
        {
            var snapshot = query.Snapshot;
            if (query.Task is null)
            {   // Dotaz na tento disk už visí:
                snapshot.State = SnapshotState.NotResponding;
                return snapshot;
            }
            int remaining = QueryTimeoutMiliseconds - (int)deadline.ElapsedMilliseconds;
            if (remaining < 0) remaining = 0;
            bool done = query.Task.Wait(remaining) || query.Task.IsCompleted;
            if (!done)
            {
                snapshot.State = SnapshotState.NotResponding;
                _AddPending(snapshot.Name, "Snapshot", query.Task, query.Stopwatch, snapshot);
                return snapshot;
            }
            _TraceIfSlow(snapshot.Name, "Snapshot", query.Stopwatch);
            return snapshot;
        }
        /// <summary>
        /// Načtení údajů disku, probíhá ve vlákně na pozadí. Typ disku se čte jako první (nečte médium), aby byl znám i u disku, který pak neodpoví.
        /// </summary>
        private void _Load()
        {
            try
            {
                var drive = Drive;
                DriveType = drive.DriveType;
                if (!drive.IsReady)
                {
                    if (State == SnapshotState.Querying) State = SnapshotState.NotReady;
                    return;
                }
                VolumeLabel = drive.VolumeLabel;
                DriveFormat = drive.DriveFormat;
                TotalSize = drive.TotalSize;
                TotalFreeSpace = drive.TotalFreeSpace;
                AvailableFreeSpace = drive.AvailableFreeSpace;
                if (State == SnapshotState.Querying) State = SnapshotState.Ready;       // Opuštěný snímek (NotResponding) už neměníme
            }
            catch (Exception ex)
            {
                ErrorText = ex.Message;
                if (State == SnapshotState.Querying) State = SnapshotState.Error;
            }
        }
        /// <summary>
        /// Vrátí true, pokud na daný disk visí dřívější opuštěný dotaz. Volitelně do <paramref name="snapshot"/> převezme známý typ disku z visícího snímku.
        /// </summary>
        /// <param name="driveName"></param>
        /// <param name="operation"></param>
        /// <param name="snapshot"></param>
        /// <returns></returns>
        private static bool _IsPending(string driveName, string operation, DriveSnapshot snapshot = null)
        {
            lock (__Pending)
            {
                if (!__Pending.TryGetValue(driveName, out var pending)) return false;
                if (snapshot != null) snapshot.DriveType = pending.Snapshot?.DriveType;
                DriveTrace.Write($"{driveName} {operation}: neprovádím, dřívější dotaz ({pending.Operation}) stále visí {pending.Stopwatch.Elapsed.TotalSeconds:N0} s");
                return true;
            }
        }
        /// <summary>
        /// Zaregistruje opuštěný (visící) dotaz; po jeho pozdním doběhnutí jej z registru odebere a zapíše do logu.
        /// </summary>
        /// <param name="driveName"></param>
        /// <param name="operation"></param>
        /// <param name="task"></param>
        /// <param name="stopwatch"></param>
        /// <param name="snapshot"></param>
        private static void _AddPending(string driveName, string operation, Task task, Stopwatch stopwatch, DriveSnapshot snapshot)
        {
            var pending = new PendingInfo() { Operation = operation, Task = task, Stopwatch = stopwatch, Snapshot = snapshot };
            lock (__Pending)
                __Pending[driveName] = pending;
            DriveTrace.Write($"{driveName} {operation}: NEODPOVÍDÁ do {QueryTimeoutMiliseconds:N0} ms, dotaz opuštěn");
            task.ContinueWith(t =>
            {
                lock (__Pending)
                {
                    if (__Pending.TryGetValue(driveName, out var current) && Object.ReferenceEquals(current, pending))
                        __Pending.Remove(driveName);
                }
                string error = (t.IsFaulted ? $", chyba {t.Exception?.GetBaseException().Message}" : "");
                DriveTrace.Write($"{driveName} {operation}: opuštěný dotaz doběhl po {stopwatch.Elapsed.TotalSeconds:N1} s{error}");
            }, TaskScheduler.Default);
        }
        /// <summary>
        /// Zapíše do logu dotaz delší než <see cref="SlowQueryMiliseconds"/>
        /// </summary>
        /// <param name="driveName"></param>
        /// <param name="operation"></param>
        /// <param name="stopwatch"></param>
        private static void _TraceIfSlow(string driveName, string operation, Stopwatch stopwatch)
        {
            if (stopwatch.ElapsedMilliseconds >= SlowQueryMiliseconds)
                DriveTrace.Write($"{driveName} {operation}: pomalá odpověď {stopwatch.ElapsedMilliseconds:N0} ms");
        }
        /// <summary>
        /// Visící (opuštěný) dotaz na disk
        /// </summary>
        private class PendingInfo
        {
            public string Operation;
            public Task Task;
            public Stopwatch Stopwatch;
            public DriveSnapshot Snapshot;
        }
        /// <summary>
        /// Registr visících dotazů, klíč = jméno disku ("H:\")
        /// </summary>
        private static readonly Dictionary<string, PendingInfo> __Pending = new Dictionary<string, PendingInfo>(StringComparer.OrdinalIgnoreCase);
        #endregion
    }
}
