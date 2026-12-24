// DropWatch 0.1.0: diagnostic plugin for the put-down freezes (2026-12-23). Not for release.
// Writes BepInEx/DropWatch.log, flushed line by line (survives a crash or a kill):
//  - "> X" / "< X n ms" around every grab/drop/throw/place method of PlayerControllerB and GrabbableObject (and every item
//    type's own override), and around every other mod's Harmony prefix/postfix/finalizer on those methods, labelled with
//    the mod's Harmony id. So the last "> " line with no matching "< " names the code the game was stuck in.
//  - a watchdog thread: "STALL" when no frame has run for StallSeconds, with the open frames; optionally one minidump.
//  - the managed stack of "Failed to create agent ... NavMesh" warnings (first 5, then every 2000th).
//  - "alive" every 10 s, so the time of the stop is known to 10 s.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using BepInEx;
using BepInEx.Configuration;
using GameNetcodeStuff;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace DropWatch
{
    [BepInPlugin(Id, "DropWatch", "0.1.0")]
    public class Plugin : BaseUnityPlugin
    {
        public const string Id = "nine78.diag.dropwatch";
        internal static Harmony H;
        internal static ConfigEntry<float> StallSeconds, DumpAfterSeconds;
        internal static ConfigEntry<bool> Dump, DumpOnlyOnMoon, WrapItemOverrides, WrapModPatches;
        internal static ConfigEntry<string> Extra;

        void Awake()
        {
            StallSeconds = Config.Bind("Watchdog", "StallSeconds", 2f, "Write a STALL line when no frame has run for this long.");
            DumpAfterSeconds = Config.Bind("Watchdog", "DumpAfterSeconds", 8f, "Write one minidump (BepInEx/DropWatch-*.dmp) when a stall lasts this long. Once per game launch.");
            Dump = Config.Bind("Watchdog", "Dump", true, "Write the minidump at all.");
            DumpOnlyOnMoon = Config.Bind("Watchdog", "DumpOnlyOnMoon", true, "Only dump while the ship has landed (moon loading stalls are normal).");
            WrapItemOverrides = Config.Bind("Wrap", "ItemOverrides", true, "Also wrap every item type's own DiscardItem/EquipItem/OnHitGround/... overrides.");
            WrapModPatches = Config.Bind("Wrap", "ModPatches", true, "Also wrap every other mod's prefix/postfix/finalizer on the watched methods.");
            Extra = Config.Bind("Wrap", "ExtraMethods",
                "SCP1507.FlamingoManager.FlamingoManager:PickupItemTrigger,SCP1507.FlamingoManager.FlamingoManager:StartEmoting," +
                "SCP1507.FlamingoManager.FlamingoManager:StopEmoting,SCP1507.FlamingoManager.FlamingoManager:CheckIfSeen," +
                "SCP1507.SCP1507Alpha.Scp1507Alpha:SpawnNewFlamingo,SCP1507.SCP1507.Scp1507:StartCallAlphaClientRpc,SCP1507.SCP1507.Scp1507:StartDance," +
                "LethalHands.LethalHands:SquareUp,LethalHands.LethalHands:SquareDown,LethalHands.LethalHands:PunchThrow,LethalHands.LethalHands:DropMainItems," +
                "EmotesAPI.CustomEmotesAPI:PlayAnimation,RoundManager:SpawnEnemyGameObject,EnemyAI:HitEnemyOnLocalClient",
                "More methods to wrap, comma separated, Full.Type.Name:Method (every overload). Missing ones are listed in the log and skipped.");

            Log.Open(Path.Combine(Paths.BepInExRootPath, "DropWatch.log"));
            Log.Line($"DropWatch 0.1.0 started {DateTime.Now:yyyy-MM-dd HH:mm:ss}; Unity {Application.unityVersion}");
            H = new Harmony(Id);
            Trace.MainThread = Thread.CurrentThread.ManagedThreadId;
            Watchdog.Start();
            var go = new GameObject("DropWatchBeat");
            DontDestroyOnLoad(go);
            go.hideFlags = HideFlags.HideAndDontSave;
            go.AddComponent<Beat>();
            SceneManager.sceneLoaded += (s, m) => { Log.Line("scene loaded: " + s.name); Beat.InstallAt = Time.realtimeSinceStartup + 2f; };
            Application.logMessageReceived += NavFlood.OnLog;
            AppDomain.CurrentDomain.UnhandledException += (s, e) => Log.Line("UNHANDLED " + e.ExceptionObject);
        }
    }

    public class Beat : MonoBehaviour
    {
        internal static float InstallAt = -1f;
        void Update()
        {
            bool onMoon = false;
            try { var sor = StartOfRound.Instance; onMoon = sor != null && sor.shipHasLanded && !sor.inShipPhase; } catch { }
            Watchdog.OnMoon = onMoon;
            Watchdog.Beat(Time.frameCount);
            if (InstallAt > 0f && Time.realtimeSinceStartup > InstallAt) { InstallAt = -1f; Installer.Run(); }
        }
    }

    internal static class Log
    {
        static StreamWriter w;
        static readonly object lk = new object();
        internal static void Open(string path)
        {
            try
            {
                if (File.Exists(path)) File.Copy(path, Path.Combine(Path.GetDirectoryName(path), "DropWatch-prev.log"), true);
                w = new StreamWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)) { AutoFlush = true };
            }
            catch { }
        }
        internal static void Line(string s)
        {
            try { lock (lk) w?.WriteLine($"{DateTime.Now:HH:mm:ss.fff} f{Watchdog.Frame} {s}"); } catch { }
        }
    }

    /// <summary>Enter/exit of wrapped methods, with a shadow stack of the open ones on the main thread.</summary>
    public static class Trace
    {
        internal static int MainThread;
        const int Max = 128;
        static readonly string[] labels = new string[Max];
        static readonly MethodBase[] methods = new MethodBase[Max];
        static readonly long[] starts = new long[Max];
        static volatile int depth;
        internal static volatile string LastDone = "(nothing yet)";
        internal static readonly Dictionary<MethodBase, string> Names = new Dictionary<MethodBase, string>();

        static string Name(MethodBase m)
        {
            if (m == null) return "?";
            lock (Names) if (Names.TryGetValue(m, out var n)) return n;
            return m.DeclaringType?.Name + "." + m.Name;
        }

        static string Ctx(object inst)
        {
            try
            {
                if (inst is PlayerControllerB p) return " [" + p.playerUsername + "]";
                if (inst is GrabbableObject g) return " [" + (g.itemProperties != null ? g.itemProperties.itemName : g.name) + " #" + g.GetInstanceID() + "]";
            }
            catch { }
            return "";
        }

        public static void PreS(MethodBase __originalMethod) => Enter(__originalMethod, null);
        public static void PreI(MethodBase __originalMethod, object __instance) => Enter(__originalMethod, __instance);
        public static void Fin(MethodBase __originalMethod, Exception __exception) => Exit(__originalMethod, __exception);

        static void Enter(MethodBase m, object inst)
        {
            try
            {
                string l = Name(m) + Ctx(inst);
                if (Thread.CurrentThread.ManagedThreadId != MainThread) { Log.Line($"[thread {Thread.CurrentThread.ManagedThreadId}] > {l}"); return; }
                int d = depth;
                if (d < Max) { labels[d] = l; methods[d] = m; starts[d] = Stopwatch.GetTimestamp(); }
                depth = d + 1;
                Log.Line(new string(' ', Math.Min(d, 40) * 2) + "> " + l);
            }
            catch { }
        }

        static void Exit(MethodBase m, Exception ex)
        {
            try
            {
                string tail = ex != null ? $" THREW {ex.GetType().Name}: {ex.Message}" : "";
                if (Thread.CurrentThread.ManagedThreadId != MainThread) { Log.Line($"[thread {Thread.CurrentThread.ManagedThreadId}] < {Name(m)}{tail}"); return; }
                int d = Math.Min(depth, Max) - 1;
                while (d >= 0 && methods[d] != m) d--;   // pop to the matching entry (a skipped prefix can leave one open)
                if (d < 0) { Log.Line("< " + Name(m) + " (no matching >)" + tail); return; }
                double ms = (Stopwatch.GetTimestamp() - starts[d]) * 1000.0 / Stopwatch.Frequency;
                string l = labels[d];
                depth = d;
                LastDone = l;
                Log.Line(new string(' ', Math.Min(d, 40) * 2) + $"< {l} {ms:0.00} ms{tail}");
            }
            catch { }
        }

        internal static string OpenFrames()
        {
            int d = Math.Min(depth, Max);
            if (d == 0) return "(none: the stop is outside the wrapped methods)";
            var sb = new StringBuilder();
            for (int i = 0; i < d; i++) sb.Append(i == 0 ? "" : " -> ").Append(labels[i]);
            return sb.ToString();
        }
    }

    internal static class Installer
    {
        static readonly HashSet<MethodBase> wrapped = new HashSet<MethodBase>();
        static readonly HashSet<string> missingSaid = new HashSet<string>();

        static readonly string[] PlayerMethods = {
            "DiscardHeldObject", "ThrowObjectServerRpc", "ThrowObjectClientRpc", "PlaceObjectServerRpc", "PlaceObjectClientRpc",
            "PlaceGrabbableObject", "SetObjectAsNoLongerHeld", "SetItemInElevator", "DropAllHeldItems", "DropAllHeldItemsAndSync",
            "DropAllHeldItemsAndSyncNonexact", "DropAllHeldItemsServerRpc", "DropAllHeldItemsClientRpc", "DestroyItemInSlot",
            "DestroyItemInSlotAndSync", "DestroyItemInSlotServerRpc", "DestroyItemInSlotClientRpc", "DespawnHeldObject",
            "DespawnHeldObjectOnClient", "BeginGrabObject", "GrabObjectServerRpc", "GrabObjectClientRpc", "SwitchToItemSlot",
            "Discard_performed", "SetSpecialGrabAnimationBool", "StartPerformingEmoteServerRpc", "StopPerformingEmoteServerRpc" };

        static readonly string[] ItemMethods = {
            "DiscardItem", "DiscardItemOnClient", "DiscardItemClientRpc", "DiscardItemServerRpc", "OnHitGround", "FallToGround",
            "OnPlaceObject", "PlayDropSFX", "EquipItem", "GrabItem", "GrabItemOnClient", "GrabServerRpc", "GrabClientRpc",
            "PocketItem", "OnBroughtToShip", "EnablePhysics", "EnableItemMeshes", "SetControlTipsForItem", "GetItemFloorPosition",
            "ChangeOwnershipOfProp", "SetScrapValue" };

        const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        static bool Usable(MethodBase m)
        {
            try
            {
                if (m == null || m.IsAbstract || m.ContainsGenericParameters || m.IsGenericMethodDefinition) return false;
                if (m.DeclaringType == null || m.DeclaringType.ContainsGenericParameters) return false;
                if (m is MethodInfo mi && typeof(System.Collections.IEnumerator).IsAssignableFrom(mi.ReturnType)) return false;
                return m.GetMethodBody() != null;
            }
            catch { return false; }
        }

        static IEnumerable<MethodBase> Declared(Type t, IEnumerable<string> names)
        {
            var set = new HashSet<string>(names);
            MethodInfo[] ms;
            try { ms = t.GetMethods(All); } catch { yield break; }
            foreach (var m in ms) if (set.Contains(m.Name)) yield return m;
        }

        static IEnumerable<Type> AllTypes()
        {
            foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (a.IsDynamic) continue;
                Type[] ts;
                try { ts = a.GetTypes(); } catch (ReflectionTypeLoadException e) { ts = e.Types.Where(x => x != null).ToArray(); } catch { continue; }
                foreach (var t in ts) yield return t;
            }
        }

        internal static void Run()
        {
            var sw = Stopwatch.StartNew();
            int before = wrapped.Count;
            var targets = new List<MethodBase>();
            targets.AddRange(Declared(typeof(PlayerControllerB), PlayerMethods));
            targets.AddRange(Declared(typeof(GrabbableObject), ItemMethods));
            if (Plugin.WrapItemOverrides.Value)
                foreach (var t in AllTypes())
                {
                    bool item;
                    try { item = t != typeof(GrabbableObject) && typeof(GrabbableObject).IsAssignableFrom(t); } catch { item = false; }
                    if (item) targets.AddRange(Declared(t, ItemMethods));
                }
            foreach (var spec in (Plugin.Extra.Value ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = spec.Trim().Split(':');
                Type t = parts.Length == 2 ? AccessTools.TypeByName(parts[0]) : null;
                var found = t == null ? new List<MethodBase>() : Declared(t, new[] { parts[1] }).ToList();
                if (found.Count == 0) { if (missingSaid.Add(spec)) Log.Line("extra method not found (skipped): " + spec.Trim()); continue; }
                targets.AddRange(found);
            }

            int failed = 0;
            foreach (var target in targets.Distinct())
            {
                if (!Usable(target)) continue;
                if (Plugin.WrapModPatches.Value)
                {
                    Patches info = null;
                    try { info = Harmony.GetPatchInfo(target); } catch { }
                    if (info != null)
                    {
                        void Each(IEnumerable<Patch> ps, string kind)
                        {
                            foreach (var p in ps)
                            {
                                if (p.owner == Plugin.Id || p.PatchMethod == null) continue;
                                string label = $"  [{p.owner}] {p.PatchMethod.DeclaringType?.Name}.{p.PatchMethod.Name} ({kind} on {target.DeclaringType?.Name}.{target.Name})";
                                if (!Wrap(p.PatchMethod, label)) failed++;
                            }
                        }
                        Each(info.Prefixes, "prefix");
                        Each(info.Postfixes, "postfix");
                        Each(info.Finalizers, "finalizer");
                        if (!wrapped.Contains(target))
                        {
                            var tr = info.Transpilers.Select(p => p.owner).Concat(info.ILManipulators.Select(p => p.owner)).Distinct().ToList();
                            if (tr.Count > 0) Log.Line($"transpilers (can't be wrapped) on {target.DeclaringType?.Name}.{target.Name}: {string.Join(", ", tr)}");
                        }
                    }
                }
                if (!Wrap(target, $"{target.DeclaringType?.Name}.{target.Name}")) failed++;
            }
            Log.Line($"wrapped {wrapped.Count - before} new methods ({wrapped.Count} in all, {failed} failed) in {sw.ElapsedMilliseconds} ms");
        }

        static bool Wrap(MethodBase m, string label)
        {
            if (wrapped.Contains(m)) return true;
            if (!Usable(m)) return true;
            wrapped.Add(m);
            lock (Trace.Names) Trace.Names[m] = label;
            try
            {
                var pre = new HarmonyMethod(typeof(Trace).GetMethod(m.IsStatic ? nameof(Trace.PreS) : nameof(Trace.PreI))) { priority = Priority.First };
                var fin = new HarmonyMethod(typeof(Trace).GetMethod(nameof(Trace.Fin))) { priority = Priority.Last };
                Plugin.H.Patch(m, prefix: pre, finalizer: fin);
                return true;
            }
            catch (Exception e)
            {
                Log.Line($"could not wrap {label}: {e.GetType().Name}: {e.Message}");
                return false;
            }
        }
    }

    internal static class NavFlood
    {
        static int n;
        internal static void OnLog(string cond, string stack, LogType type)
        {
            try
            {
                if (type != LogType.Warning || cond == null || !cond.StartsWith("Failed to create agent")) return;
                n++;
                Watchdog.NavCount = n;
                if (n <= 5 || n % 2000 == 0)
                    Log.Line($"NAVMESH warning #{n}, called from: " + new StackTrace(1, false).ToString().Replace("\r", "").Replace("\n", " | "));
            }
            catch { }
        }
    }

    internal static class Watchdog
    {
        static long lastBeat;
        internal static volatile int Frame;
        internal static volatile bool OnMoon;
        internal static volatile int NavCount;

        internal static void Beat(int f) { Frame = f; Interlocked.Exchange(ref lastBeat, DateTime.UtcNow.Ticks); }

        internal static void Start() => new Thread(Run) { IsBackground = true, Name = "DropWatch watchdog" }.Start();

        static void Run()
        {
            bool stuck = false, dumped = false, said30 = false;
            DateTime lastAlive = DateTime.UtcNow;
            while (true)
            {
                Thread.Sleep(250);
                try
                {
                    long b = Interlocked.Read(ref lastBeat);
                    if (b == 0) continue;
                    double s = TimeSpan.FromTicks(DateTime.UtcNow.Ticks - b).TotalSeconds;
                    if (!stuck && s > Plugin.StallSeconds.Value)
                    {
                        stuck = true; said30 = false;
                        Log.Line($"STALL: no frame for {s:0.0} s (on a moon: {OnMoon}). Open, outermost first: {Trace.OpenFrames()}. Last finished: {Trace.LastDone}. Free memory {FreeMB()} MB");
                    }
                    if (stuck && !said30 && s > 30)
                    {
                        said30 = true;
                        Log.Line($"STALL still, {s:0} s. Open: {Trace.OpenFrames()}");
                    }
                    if (stuck && !dumped && Plugin.Dump.Value && s > Plugin.DumpAfterSeconds.Value && (OnMoon || !Plugin.DumpOnlyOnMoon.Value))
                    {
                        dumped = true;
                        WriteDump();
                    }
                    if (stuck && s < 0.5)
                    {
                        stuck = false;
                        Log.Line("running again");
                    }
                    if (!stuck && (DateTime.UtcNow - lastAlive).TotalSeconds >= 10)
                    {
                        lastAlive = DateTime.UtcNow;
                        Log.Line($"alive (on a moon: {OnMoon}, navmesh warnings so far: {NavCount}, free memory {FreeMB()} MB)");
                    }
                }
                catch { }
            }
        }

        [DllImport("dbghelp.dll", SetLastError = true)]
        static extern bool MiniDumpWriteDump(IntPtr hProcess, uint processId, IntPtr hFile, uint dumpType, IntPtr exceptionParam, IntPtr userStreamParam, IntPtr callbackParam);

        static void WriteDump()
        {
            try
            {
                string path = Path.Combine(Paths.BepInExRootPath, $"DropWatch-{DateTime.Now:yyyyMMdd-HHmmss}.dmp");
                Log.Line("writing minidump " + Path.GetFileName(path));
                var p = Process.GetCurrentProcess();
                using (var fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
                {
                    // MiniDumpNormal | MiniDumpWithThreadInfo | MiniDumpWithUnloadedModules: every thread's stack, small file
                    bool ok = MiniDumpWriteDump(p.Handle, (uint)p.Id, fs.SafeFileHandle.DangerousGetHandle(), 0x1000 | 0x20, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                    Log.Line(ok ? $"minidump written ({fs.Length / 1024} KB)" : "minidump failed, error " + Marshal.GetLastWin32Error());
                }
            }
            catch (Exception e) { Log.Line("minidump failed: " + e.Message); }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct MemoryStatus { public uint Length, Load; public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual; }

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

        static int FreeMB()
        {
            try { var m = new MemoryStatus { Length = (uint)Marshal.SizeOf(typeof(MemoryStatus)) }; return GlobalMemoryStatusEx(ref m) ? (int)(m.AvailPhys / (1024 * 1024)) : -1; }
            catch { return -1; }
        }
    }
}
