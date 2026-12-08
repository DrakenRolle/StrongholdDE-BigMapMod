using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace BigMapMod
{
    /// <summary>
    /// What the exporter and the player's side share about one export. The exporter (MapExport.Run) reports
    /// progress and its result here; the runner shows them. Report and Abort may be called from any thread: the
    /// values are only stored, the screen is updated by the runner on the main thread.
    /// </summary>
    internal sealed class MapImageJob
    {
        public readonly string Trigger;
        public readonly DateTime Started = DateTime.Now;
        private volatile float fraction;
        private volatile bool abort;

        /// <summary>Set by the exporter as soon as the file name is known, so that an unfinished file can be removed.</summary>
        public string OutputPath;
        /// <summary>Set by the exporter when the file is complete and closed.</summary>
        public bool Completed;
        public int Width, Height;
        public long Bytes;

        public MapImageJob(string trigger)
        {
            Trigger = trigger;
        }

        public float Fraction { get { return fraction; } }
        public bool AbortRequested { get { return abort; } }

        public void Report(float done)
        {
            fraction = done < 0f ? 0f : done > 1f ? 1f : done;
        }

        public void Abort()
        {
            abort = true;
        }
    }

    /// <summary>A reason not to export now, meant for the player (the box shows it as it is).</summary>
    internal sealed class MapImageRefused : Exception
    {
        public MapImageRefused(string message) : base(message) { }
    }

    /// <summary>
    /// The player's side of the map image: a button in the game's menu (Esc; in the map editor and in a running
    /// single player game), a hotkey, the progress text while the picture is made, and the result.
    /// Nothing of it runs before the button or the hotkey is used, apart from one key test per frame.
    /// </summary>
    internal static class MapImageUi
    {
        // KeyManager's own key encoding: Unity KeyCode in the low 16 bits plus modifier flags
        private const int ShiftFlag = 0x10000, CtrlFlag = 0x20000, AltFlag = 0x40000, MultiplayerFlag = 0x80000;

        internal static ConfigEntry<bool> OpenFolder;
        private static int gameKey;                       // 0 = no hotkey
        private static string gameKeyText = "";
        private static bool clashChecked, keyFailed;
        private static Noesis.Button menuButton;
        private static HUD_IngameMenuRef menu;

        internal static bool German
        {
            // FatControler reads the language once at start from the first line of Assets/Text/stronghold.txt
            get
            {
                try { return FatControler.german || string.Equals(FatControler.locale, "dede", StringComparison.OrdinalIgnoreCase); }
                catch (Exception) { return false; }
            }
        }

        internal static string ButtonText(bool de) { return de ? "Karte als Bild exportieren" : "Export map as picture"; }

        public static void Install(Harmony h, ConfigFile cfg)
        {
            ConfigEntry<KeyboardShortcut> key = cfg.Bind("MapImage", "Hotkey", new KeyboardShortcut(KeyCode.F11, KeyCode.LeftControl),
                "Key that exports the whole map that is open right now (map editor or a running single player game) into one picture. " +
                "The same as the button \"Export map as picture\" in the game's menu (Esc). Escape stops an export. Leave empty for no key.");
            OpenFolder = cfg.Bind("MapImage", "OpenFolder", true,
                "After the export, open the folder of the picture in the Windows Explorer with the new file selected.");
            gameKey = GameKeyCode(key.Value, out gameKeyText);

            menu = new HUD_IngameMenuRef();
            h.Patch(AccessTools.Method(typeof(Stronghold1DE.HUD_IngameMenu), "Init"), postfix: new HarmonyMethod(typeof(MapImageUi), "AfterMenuInit"));
            if (gameKey != 0)
                h.Patch(AccessTools.Method(typeof(KeyManager), "Update"), postfix: new HarmonyMethod(typeof(MapImageUi), "AfterKeys"));
            Plugin.L.LogInfo("map image: button in the game's menu, hotkey " + (gameKey != 0 ? gameKeyText + " (game code " + gameKey + ")" : "off"));
        }

        /// <summary>Turns the configured shortcut into KeyManager's code (KeyCode | modifier flags); 0 = none.</summary>
        internal static int GameKeyCode(KeyboardShortcut k, out string text)
        {
            text = "";
            if (k.MainKey == KeyCode.None)
                return 0;
            int code = (int)k.MainKey;
            if (code <= 0 || code > 0xFFFF)
                return 0;
            List<string> parts = new List<string>();
            foreach (KeyCode m in k.Modifiers)
            {
                switch (m)
                {
                    case KeyCode.LeftControl: case KeyCode.RightControl: code |= CtrlFlag; break;
                    case KeyCode.LeftShift: case KeyCode.RightShift: code |= ShiftFlag; break;
                    case KeyCode.LeftAlt: case KeyCode.RightAlt: case KeyCode.AltGr: code |= AltFlag; break;
                    default:
                        Plugin.L.LogWarning("map image: hotkey modifier " + m + " is not supported (only Ctrl, Shift, Alt), it is ignored");
                        break;
                }
            }
            if ((code & CtrlFlag) != 0) parts.Add("Ctrl");
            if ((code & ShiftFlag) != 0) parts.Add("Shift");
            if ((code & AltFlag) != 0) parts.Add("Alt");
            parts.Add(k.MainKey.ToString());
            text = string.Join("+", parts.ToArray());
            return code;
        }

        // ---------------------------------------------------------------- the button in the game's menu

        /// <summary>
        /// Runs every time the menu opens (HUD_Main.InGameOptions calls Init right before it shows the menu).
        /// The first time for a menu the button is added below "Save"/"Load"/"Workshop"; every time its state is set and
        /// the menu frame grows by one button, because Init sets the frame back to the game's height for eight buttons.
        /// </summary>
        public static void AfterMenuInit(Stronghold1DE.HUD_IngameMenu __instance)
        {
            try
            {
                if (menuButton == null || !menu.Owns(__instance, menuButton))
                    AddButton(__instance);
                if (menuButton == null)
                    return;
                int mode = menu.Mode(__instance);
                bool multiplayer = mode == 1 || Director.instance == null || Director.instance.MultiplayerGame;
                menuButton.Visibility = multiplayer ? Noesis.Visibility.Collapsed : Noesis.Visibility.Visible;
                menuButton.IsEnabled = Director.instance != null && Director.instance.SimRunning && !MapImageRunner.Busy;
                if (!multiplayer)
                {
                    Noesis.Grid root = menu.LayoutRoot(__instance);
                    if (root != null)
                        root.Height = root.Height + Slot(menu.Save(__instance));
                }
                CheckHotkeyClash();
            }
            catch (Exception e)
            {
                Plugin.L.LogError("map image: menu button update failed: " + e);
            }
        }

        private static float Slot(Noesis.FrameworkElement model)
        {
            // margin above plus the button's height; the style draws 31 pixels with -1.5 margins = 28
            float h = model != null && model.ActualHeight > 1f ? model.ActualHeight : 28f;
            float top = model != null ? model.Margin.Top : 10f;
            return h + top;
        }

        private static string Describe(Noesis.FrameworkElement e)
        {
            if (e == null) return "null";
            return e.GetType().Name + " '" + e.Name + "' w=" + e.Width + " h=" + e.Height + " actual=" + e.ActualWidth + "x" + e.ActualHeight +
                   " margin=" + e.Margin.Left + "," + e.Margin.Top + "," + e.Margin.Right + "," + e.Margin.Bottom +
                   " vis=" + e.Visibility + " ha=" + e.HorizontalAlignment + " va=" + e.VerticalAlignment;
        }

        private static void AddButton(Stronghold1DE.HUD_IngameMenu m)
        {
            menuButton = null;
            Noesis.Button model = menu.Options(m);
            Noesis.Panel panel = m.FindName("LeftPanel") as Noesis.Panel;
            if (panel == null && model != null)
                panel = model.Parent as Noesis.Panel;
            if (model == null || panel == null)
            {
                Plugin.L.LogWarning("map image: the game's menu has changed, no button (options button: " + (model != null) +
                    ", panel: " + (panel != null) + "); the hotkey still works");
                return;
            }
            // layout information, so that a wrong position can be corrected from the log
            Plugin.L.LogInfo("map image: menu panel " + Describe(panel) + ", " + panel.Children.Count + " children, frame " + Describe(menu.LayoutRoot(m)));
            int at = -1;
            for (int i = 0; i < panel.Children.Count; i++)
            {
                Noesis.FrameworkElement c = panel.Children[i] as Noesis.FrameworkElement;
                Plugin.L.LogInfo("   child " + i + ": " + Describe(c));
                if (c == model)
                    at = i;
            }

            Noesis.Button b = new Noesis.Button();
            b.Name = "ButtonExportMapPicture";
            b.Style = model.Style;
            b.Width = model.Width;
            b.Margin = model.Margin;
            b.HorizontalAlignment = model.HorizontalAlignment;
            b.VerticalAlignment = model.VerticalAlignment;
            // the game's button style shows its label from attached properties, not from Content
            b.SetValue(Stronghold1DE.PropEx.TextCentreProperty, ButtonText(German));
            b.SetValue(Stronghold1DE.PropEx.TextLeftProperty, "");
            b.SetValue(Stronghold1DE.PropEx.TextRightProperty, "");
            b.MouseEnter += Stronghold1DE.MainViewModel.Instance.CommonRedButtonEnter;    // the game's hover sound
            b.Click += delegate (object s, Noesis.RoutedEventArgs e) { MenuClicked(); };
            // after Save, Load and Workshop, before Options
            if (at >= 0)
                panel.Children.Insert(at, b);
            else
                panel.Children.Add(b);
            menuButton = b;
            Plugin.L.LogInfo("map image: added menu button at " + (at >= 0 ? at : panel.Children.Count - 1) + ": " + Describe(b));
        }

        private static void MenuClicked()
        {
            try
            {
                Plugin.L.LogInfo("map image: menu button clicked");
                // close the menu the way Esc does (that also enables the scenario editor again)
                Stronghold1DE.MainViewModel vm = Stronghold1DE.MainViewModel.Instance;
                if (vm.Show_HUD_IngameMenu)
                {
                    if (vm.HUDmain != null)
                        vm.HUDmain.InGameOptions(null, null);
                    else
                        vm.HUDIngameMenu.Close();
                }
                MapImageRunner.Begin("menu");
            }
            catch (Exception e)
            {
                Plugin.L.LogError("map image: menu button failed: " + e);
            }
        }

        // ---------------------------------------------------------------- the hotkey

        /// <summary>
        /// After the game's own key handling. KeyManager registers no key while a text field has the keyboard
        /// (FatControler.NoesisHasKeyboard), and IsKeyPressed compares Shift, Ctrl and Alt exactly.
        /// </summary>
        public static void AfterKeys(KeyManager __instance)
        {
            // during an export KeyManager.Update is held (its key states stand still): nothing to read
            if (keyFailed || ExportHold.Holding || MapImageRunner.Busy)
                return;
            try
            {
                if (!__instance.IsKeyPressed((KeyCode)gameKey))
                    return;
                string why = Refusal(__instance);
                CheckHotkeyClash();
                if (why != null)
                {
                    Plugin.L.LogInfo("map image: hotkey " + gameKeyText + " ignored (" + why + ")");
                    return;
                }
                Plugin.L.LogInfo("map image: hotkey " + gameKeyText + " pressed");
                MapImageRunner.Begin("hotkey");
            }
            catch (Exception e)
            {
                keyFailed = true;
                Plugin.L.LogError("map image: hotkey check failed, the hotkey is off for this session: " + e);
            }
        }

        private static string Refusal(KeyManager k)
        {
            if (k.HotKeySelectorMode) return "the game's hotkey settings are open";
            if (FatControler.instance != null && FatControler.instance.NoesisHasKeyboard) return "a text field has the keyboard";
            if (Director.instance == null || !Director.instance.SimRunning) return "no map is open";
            if (Director.instance.MultiplayerGame) return "multiplayer";
            Stronghold1DE.MainViewModel vm = Stronghold1DE.MainViewModel.Instance;
            if (vm == null) return "no game screen";
            if (vm.Show_HUD_IngameMenu || vm.Show_HUD_Confirmation || vm.Show_HUD_LoadSaveRequester || vm.Show_HUD_Options)
                return "a menu is open";
            return null;
        }

        /// <summary>Warns once if one of the game's own hotkeys uses the same keys (the player can change both).</summary>
        private static void CheckHotkeyClash()
        {
            if (clashChecked || gameKey == 0 || KeyManager.instance == null)
                return;
            clashChecked = true;
            try
            {
                int[,] map = (int[,])AccessTools.Field(typeof(KeyManager), "functionMap").GetValue(KeyManager.instance);
                for (int f = 0; f < map.GetLength(0); f++)
                {
                    for (int j = 0; j < map.GetLength(1); j++)
                    {
                        int v = map[f, j];
                        if (v != -1 && (v & ~MultiplayerFlag) == gameKey)
                            Plugin.L.LogWarning("map image: hotkey " + gameKeyText + " is also the game's key for " + (Enums.KeyFunctions)f +
                                ((v & MultiplayerFlag) != 0 ? " (multiplayer only)" : "") + "; both will react. Change [MapImage] Hotkey or the game's key.");
                    }
                }
            }
            catch (Exception e)
            {
                Plugin.L.LogWarning("map image: could not compare the hotkey with the game's keys: " + e.Message);
            }
        }

        // ---------------------------------------------------------------- after the export

        /// <summary>The game's own message box with one OK button, made as large as its message variant.</summary>
        internal static bool ShowResult(string title, string message)
        {
            try
            {
                Stronghold1DE.MainViewModel vm = Stronghold1DE.MainViewModel.Instance;
                Stronghold1DE.HUD_ConfirmationPopup.ShowOK(title, null);
                Stronghold1DE.HUD_ConfirmationPopup p = vm.HUDConfirmationPopup;
                // ShowOK keeps the "no" action of the previous question, which Esc would run (for example the menu's
                // "show the menu again")
                AccessTools.Field(typeof(Stronghold1DE.HUD_ConfirmationPopup), "noAction").SetValue(p, null);
                vm.ConfirmationPanelHeight = "270";
                vm.ConfirmationPanelWidth = "650";
                vm.ConfirmationPanelWidth2 = "620";
                vm.ConfirmationPanelWidthView = "702";
                vm.ConfirmationPanelHeightView = "327";
                Stronghold1DE.HUD_ConfirmationPopup.ConfirmationHeight = 270;
                Stronghold1DE.HUD_ConfirmationPopup.ConfirmationWidth = 650;
                vm.ConfirmationMessage = message;
                if (vm.FrontEndMenu != null)
                    vm.FrontEndMenu.UpdateFrontMenuPopupScale();
                return true;
            }
            catch (Exception e)
            {
                Plugin.L.LogWarning("map image: the game's message box could not be shown (" + e.Message + "), the message is shown at the top instead");
                return false;
            }
        }

        /// <summary>Opens the Windows Explorer with the file selected. explorer.exe is a window program: no console appears.</summary>
        internal static void OpenExplorer(string file)
        {
            try
            {
                string full = Path.GetFullPath(file).Replace('/', '\\');      // /select needs backslashes
                string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                string exe = string.IsNullOrEmpty(win) ? "explorer.exe" : Path.Combine(win, "explorer.exe");
                ProcessStartInfo si = new ProcessStartInfo(exe, ExplorerArguments(full));
                si.UseShellExecute = false;
                using (Process p = Process.Start(si))
                {
                    // explorer hands the request to the running Explorer and ends; its exit code means nothing
                }
                Plugin.L.LogInfo("map image: opened the Explorer: " + exe + " " + si.Arguments);
            }
            catch (Exception e)
            {
                Plugin.L.LogWarning("map image: could not open the Explorer: " + e.Message);
            }
        }

        internal static string ExplorerArguments(string fullPath)
        {
            return "/select,\"" + fullPath + "\"";
        }

        internal static string ProgressText(float fraction, bool de, bool stopping)
        {
            if (stopping)
                return de ? "Export wird abgebrochen ..." : "Stopping the export ...";
            int pc = (int)Math.Floor(fraction * 100f);
            if (pc > 99 && fraction < 1f) pc = 99;
            return (de ? "Karte wird als Bild exportiert ... " : "Exporting the map as a picture ... ") + pc + " %\n" +
                   (de ? "(Esc bricht ab)" : "(Esc to stop)");
        }

        internal static string SizeText(long bytes, bool de)
        {
            return (bytes / 1048576.0).ToString("0.0", de ? CultureInfo.GetCultureInfo("de-DE") : CultureInfo.InvariantCulture) + " MB";
        }

        /// <summary>The player's words for the export's refusals (ExportHold.Refusal); other texts stay as they are.</summary>
        internal static string Reason(string why, bool de)
        {
            if (!de || why == null) return why;
            switch (why)
            {
                case "no map is loaded": return "Es ist keine Karte geladen.";
                case "not in multiplayer": return "Im Mehrspielermodus nicht möglich.";
                case "the map is being rotated": return "Die Karte wird gerade gedreht.";
                case "the map is still starting": return "Die Karte startet noch.";
                case "an export is already running": return "Ein Export läuft bereits.";
                case "stopped with Escape": return "Mit Esc abgebrochen.";
                default: return why;
            }
        }

        internal static void Result(MapImageJob job, Exception error, bool de, out string title, out string message)
        {
            if (error == null && job.Completed)
            {
                title = de ? "Karte als Bild gespeichert" : "Map saved as picture";
                message = Path.GetFileName(job.OutputPath) + "\n" + job.Width + " x " + job.Height + (de ? " Pixel, " : " pixels, ") + SizeText(job.Bytes, de);
            }
            else
            {
                string why = error != null ? Reason(error.Message, de) : (de ? "abgebrochen" : "stopped");
                if (why.Length > 140) why = why.Substring(0, 140) + " ...";
                title = de ? "Export fehlgeschlagen" : "Export failed";
                message = why + (error is MapImageRefused || error is OperationCanceledException ? "" :
                    "\n" + (de ? "Einzelheiten: BepInEx/LogOutput.log" : "Details: BepInEx/LogOutput.log"));
            }
        }

        /// <summary>The private parts of the game's menu, found once by name.</summary>
        private sealed class HUD_IngameMenuRef
        {
            private readonly FieldInfo root, save, options, mode;

            public HUD_IngameMenuRef()
            {
                Type t = typeof(Stronghold1DE.HUD_IngameMenu);
                root = AccessTools.Field(t, "RefLayoutRoot");
                save = AccessTools.Field(t, "RefButtonSave");
                options = AccessTools.Field(t, "RefButtonOptions");
                mode = AccessTools.Field(t, "menuMode");
                if (root == null || save == null || options == null || mode == null)
                    Plugin.L.LogWarning("map image: fields of the game's menu not found (root " + (root != null) + ", save " + (save != null) +
                        ", options " + (options != null) + ", mode " + (mode != null) + ")");
            }

            public Noesis.Grid LayoutRoot(Stronghold1DE.HUD_IngameMenu m) { return root != null ? root.GetValue(m) as Noesis.Grid : null; }
            public Noesis.Button Save(Stronghold1DE.HUD_IngameMenu m) { return save != null ? save.GetValue(m) as Noesis.Button : null; }
            public Noesis.Button Options(Stronghold1DE.HUD_IngameMenu m) { return options != null ? options.GetValue(m) as Noesis.Button : null; }
            public int Mode(Stronghold1DE.HUD_IngameMenu m) { return mode != null ? Convert.ToInt32(mode.GetValue(m)) : 0; }

            public bool Owns(Stronghold1DE.HUD_IngameMenu m, Noesis.Button b)
            {
                Noesis.Button o = Options(m);
                return o != null && b.Parent != null && b.Parent == o.Parent;
            }
        }
    }

    /// <summary>
    /// Runs one export on its own object, shows the progress over the game's screen and the result afterwards, and
    /// removes itself. The object exists only while an export runs.
    ///
    /// The export is an iterator (MapExport.Run) that this runner steps with MoveNext from its own coroutine and
    /// passes on whatever it yields. Unity never owns the export iterator, so its finally blocks (which put the game
    /// back) always run: on an exception on the way out of MoveNext, and through Dispose when the runner stops early
    /// (Escape, the object destroyed, the game closed).
    ///
    /// The progress is drawn by Noesis on the game's main camera; Noesis draws only into its own camera
    /// (NoesisView.BeginCameraRendering), so the export's capture camera never sees it. If the Noesis text cannot be
    /// made, Unity's OnGUI draws it instead; that goes to the screen only, never into a camera's render texture.
    /// </summary>
    internal sealed class MapImageRunner : MonoBehaviour
    {
        private static MapImageRunner current;
        public static bool Busy { get { return current != null; } }

        private MapImageJob job;
        private IEnumerator work;
        private bool finished;
        private Noesis.Grid shade;
        private Noesis.TextBlock text;
        private string guiText;           // OnGUI fallback; null = nothing to draw
        private float guiUntil;
        private int shownPercent = -1;
        private bool shownStopping;

        public static void Begin(string trigger)
        {
            if (current != null)
            {
                Plugin.L.LogInfo("map image: an export is already running");
                return;
            }
            GameObject go = new GameObject("BigMapMod.MapImage");
            DontDestroyOnLoad(go);
            current = go.AddComponent<MapImageRunner>();
            current.job = new MapImageJob(trigger);
            Plugin.L.LogInfo("map image: export started (" + trigger + ")");
            current.ShowProgress();
            current.StartCoroutine(current.Drive());
        }

        private IEnumerator Drive()
        {
            yield return null;                      // one frame for the menu to close and the progress text to appear
            Exception error = null;
            try
            {
                work = MapExport.Run(job);
            }
            catch (Exception e)
            {
                error = e;
            }
            while (work != null)
            {
                object step;
                try
                {
                    if (!work.MoveNext())
                        break;
                    step = work.Current;
                }
                catch (Exception e)
                {
                    error = e;                      // the exporter's finally blocks have run on the way out
                    break;
                }
                yield return step;                  // whatever the exporter waits for (null, WaitForEndOfFrame)
            }
            StopWork();
            finished = true;
            try
            {
                Finish(error);
            }
            catch (Exception e)
            {
                // the runner must go away in any case: while it exists the button is greyed out and the hotkey is
                // ignored (Busy), and its veil would stay over the game
                Plugin.L.LogError("map image: showing the result failed: " + e);
                HideProgress();
                Destroy(gameObject);
            }
        }

        private void StopWork()
        {
            // Dispose runs the finally blocks of an export that did not get to its end (restores the game's state)
            IDisposable d = work as IDisposable;
            work = null;
            if (d != null)
            {
                try { d.Dispose(); }
                catch (Exception e) { Plugin.L.LogError("map image: clean-up after the export failed: " + e); }
            }
        }

        private void Finish(Exception error)
        {
            double secs = (DateTime.Now - job.Started).TotalSeconds;
            if (error == null && job.Completed)
                Plugin.L.LogInfo("map image: written " + job.OutputPath + " (" + job.Width + " x " + job.Height + " pixels, " + job.Bytes +
                    " bytes) in " + secs.ToString("0.0", CultureInfo.InvariantCulture) + " s");
            else if (error is MapImageRefused || error is OperationCanceledException)
            {
                Plugin.L.LogInfo("map image: no picture after " + secs.ToString("0.0", CultureInfo.InvariantCulture) + " s: " + error.Message);
                RemoveUnfinished();
            }
            else
            {
                Plugin.L.LogError("map image: export failed after " + secs.ToString("0.0", CultureInfo.InvariantCulture) + " s: " +
                    (error != null ? error.ToString() : "the exporter ended without a picture"));
                RemoveUnfinished();
            }
            HideProgress();
            string title, message;
            MapImageUi.Result(job, error, MapImageUi.German, out title, out message);
            bool boxShown = MapImageUi.ShowResult(title, message);
            if (error == null && job.Completed && MapImageUi.OpenFolder != null && MapImageUi.OpenFolder.Value)
                MapImageUi.OpenExplorer(job.OutputPath);
            if (boxShown)
            {
                Destroy(gameObject);
            }
            else
            {
                guiText = title + "\n" + message;
                guiUntil = Time.realtimeSinceStartup + 12f;
            }
        }

        private void RemoveUnfinished()
        {
            // the PNG writer removes its own "<file>.part"; this is for a finished file whose job did not complete
            try
            {
                if (!job.Completed && !string.IsNullOrEmpty(job.OutputPath))
                {
                    foreach (string p in new[] { job.OutputPath, job.OutputPath + ".part" })
                    {
                        if (File.Exists(p))
                        {
                            File.Delete(p);
                            Plugin.L.LogInfo("map image: removed the unfinished file " + p);
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Plugin.L.LogWarning("map image: could not remove the unfinished file " + job.OutputPath + ": " + e.Message);
            }
        }

        private void Update()
        {
            if (!finished)
            {
                // Escape stops the export. KeyManager is held during the export, so the game itself does not react.
                if (!job.AbortRequested && Input.GetKeyDown(KeyCode.Escape))
                {
                    Plugin.L.LogInfo("map image: Escape pressed, stopping");
                    job.Abort();
                }
                ShowProgress();
            }
            else if (guiText != null && Time.realtimeSinceStartup > guiUntil)
            {
                Destroy(gameObject);
            }
        }

        private void OnApplicationQuit()
        {
            if (!finished && work != null)
            {
                Plugin.L.LogWarning("map image: the game is closing, export stopped");
                StopWork();
                RemoveUnfinished();
            }
        }

        private void OnDestroy()
        {
            if (!finished && work != null)
            {
                // the object went away while the export ran
                Plugin.L.LogWarning("map image: export stopped before its end");
                StopWork();
                RemoveUnfinished();
            }
            HideProgress();
            if (current == this)
                current = null;
        }

        // ---------------------------------------------------------------- progress on the screen

        private void ShowProgress()
        {
            float fraction = job.Fraction;
            int pc = (int)Math.Floor(fraction * 100f);
            bool stopping = job.AbortRequested;
            if (pc == shownPercent && stopping == shownStopping)
                return;
            shownPercent = pc;
            shownStopping = stopping;
            string s = MapImageUi.ProgressText(fraction, MapImageUi.German, stopping);
            if (text == null && guiText == null)
                MakeNoesisText();
            if (text != null)
            {
                try
                {
                    text.Text = s;
                    return;
                }
                catch (Exception e)
                {
                    Plugin.L.LogWarning("map image: progress text failed (" + e.Message + "), using OnGUI");
                    text = null;
                }
            }
            guiText = s;
            guiUntil = float.MaxValue;
        }

        private void MakeNoesisText()
        {
            try
            {
                Stronghold1DE.IngameUIScreens ui = Stronghold1DE.MainViewModel.Instance != null ? Stronghold1DE.MainViewModel.Instance.IngameUI : null;
                Noesis.Grid root = ui != null ? ui.Content as Noesis.Grid : null;
                if (root == null)
                {
                    Plugin.L.LogWarning("map image: the game's screen has no root grid, the progress is shown with OnGUI");
                    guiText = "";
                    return;
                }
                // A dark veil over the whole screen above every game panel: it shows that the game is busy and keeps
                // clicks away from the game's buttons while the export holds the game still.
                Noesis.Grid g = new Noesis.Grid();
                g.Background = new Noesis.SolidColorBrush(Noesis.Color.FromArgb(0x88, 0, 0, 0));
                g.IsHitTestVisible = true;
                Noesis.Grid.SetRow(g, 0);
                Noesis.Grid.SetColumn(g, 0);
                Noesis.Grid.SetRowSpan(g, 4);
                Noesis.Grid.SetColumnSpan(g, 4);
                Noesis.Panel.SetZIndex(g, 20);
                Noesis.TextBlock t = new Noesis.TextBlock();
                t.FontSize = 40f;
                t.Foreground = new Noesis.SolidColorBrush(Noesis.Color.FromArgb(0xFF, 0xEF, 0xF3, 0xC6));   // the game's text colour
                t.HorizontalAlignment = Noesis.HorizontalAlignment.Center;
                t.VerticalAlignment = Noesis.VerticalAlignment.Center;
                t.TextAlignment = Noesis.TextAlignment.Center;
                g.Children.Add(t);
                root.Children.Add(g);
                shade = g;
                text = t;
            }
            catch (Exception e)
            {
                Plugin.L.LogWarning("map image: no progress text in the game's screen (" + e.Message + "), using OnGUI");
                shade = null;
                text = null;
                guiText = "";
            }
        }

        private void HideProgress()
        {
            if (shade != null)
            {
                try
                {
                    // first out of sight and out of the hit test: a veil left behind by a failed removal would keep
                    // every click away from the game (FatControler.overNoesisGUI hit-tests the Noesis tree)
                    shade.IsHitTestVisible = false;
                    shade.Visibility = Noesis.Visibility.Collapsed;
                }
                catch (Exception e)
                {
                    Plugin.L.LogWarning("map image: could not hide the progress text: " + e.Message);
                }
                try
                {
                    Noesis.Panel p = shade.Parent as Noesis.Panel;
                    if (p != null)
                        p.Children.Remove(shade);
                }
                catch (Exception e)
                {
                    Plugin.L.LogWarning("map image: could not remove the progress text: " + e.Message);
                }
            }
            shade = null;
            text = null;
            guiText = null;
        }

        private GUIStyle guiStyle;

        private void OnGUI()
        {
            if (string.IsNullOrEmpty(guiText) || Event.current.type != EventType.Repaint)
                return;
            if (guiStyle == null)
            {
                guiStyle = new GUIStyle(GUI.skin.box);
                guiStyle.alignment = TextAnchor.MiddleCenter;
                guiStyle.wordWrap = true;
                guiStyle.normal.textColor = new Color(0.94f, 0.95f, 0.78f);
            }
            guiStyle.fontSize = Mathf.Max(14, Screen.height / 40);         // 54 pixels at 2160 lines
            float w = Screen.width * 0.6f, h = guiStyle.fontSize * 5f;
            GUI.Box(new Rect((Screen.width - w) / 2f, Screen.height * 0.1f, w, h), guiText, guiStyle);
        }
    }
}
