using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace HoverTranslate
{
    public partial class TranslatorApp : Application
    {
        private const int HOTKEY_TRANSLATE = 9001;
        private const int HOTKEY_SWITCH = 9002;
        private const int HOTKEY_TOGGLE = 9003;

        private AppConfig _cfg;
        private TranslationService _service;
        private CardWindow _card;
        private Forms.NotifyIcon _tray;
        private Forms.ContextMenuStrip _menu;
        private Forms.ToolStripMenuItem _miHover;
        private Forms.ToolStripMenuItem _miTargetZh;
        private Forms.ToolStripMenuItem _miTargetEn;
        private Forms.ToolStripMenuItem _miTargetBoth;
        private Forms.ToolStripMenuItem _miAnchorMouse;
        private Forms.ToolStripMenuItem _miAnchorRight;
        private Forms.ToolStripMenuItem _miAnchorCorner;
        private Forms.ToolStripMenuItem _miDark;
        private Forms.ToolStripMenuItem _miShowSrc;
        private Forms.ToolStripMenuItem _miQuiet;
        private Forms.ToolStripMenuItem _miAutoDim;
        private Forms.ToolStripMenuItem _miSel;
        private Forms.ToolStripMenuItem _miFontBig;
        private Forms.ToolStripMenuItem _miFontMid;
        private Forms.ToolStripMenuItem _miFontSmall;
        private Forms.ToolStripMenuItem _miAutoStart;
        private Forms.ToolStripMenuItem _miAutoStartDiag;
        private readonly System.Collections.Generic.Dictionary<int, Forms.ToolStripMenuItem> _miDelay =
            new System.Collections.Generic.Dictionary<int, Forms.ToolStripMenuItem>();
        private Forms.ToolStripMenuItem _indMenu;
        private readonly System.Collections.Generic.Dictionary<int, Forms.ToolStripMenuItem> _miLift =
            new System.Collections.Generic.Dictionary<int, Forms.ToolStripMenuItem>();
        private readonly System.Collections.Generic.Dictionary<string, Forms.ToolStripMenuItem> _miIndustry =
            new System.Collections.Generic.Dictionary<string, Forms.ToolStripMenuItem>(StringComparer.Ordinal);

        /// <summary>自检模式：不弹卡片、不建托盘图标，只跑开关逻辑。</summary>
        internal bool Headless;

        /// <summary>这次是不是开机自启拉起来的（带了 --autostart 参数）。</summary>
        internal static bool BootMode;

        private const string SignalName = "HoverTranslate.AlreadyRunning.Signal";
        private static EventWaitHandle _alreadyRunningSignal;

        private DispatcherTimer _timer;
        private HwndSource _hotkeyHost;

        private POINT _lastPos = new POINT(-1, -1);
        private DateTime _stillSince = DateTime.MinValue;
        private POINT _lastTrigger = new POINT(-99999, -99999);
        private bool _busy;
        private int _requestId;
        private DispatcherTimer _selTimer;
        private DispatcherTimer _pendingWatch;
        private int _pendingReq;
        private string _lastSelection;
        private bool _selProbeBusy;
        private bool _explainingSelection;
        private DateTime _suppressHoverUntil = DateTime.MinValue;
        private DateTime _cardShownAt = DateTime.MinValue;

        [STAThread]
        public static void Main(string[] args)
        {
            bool allowMultiple = false;
            if (args != null)
            {
                foreach (string a in args)
                {
                    if (string.Equals(a, "--selftest", StringComparison.OrdinalIgnoreCase))
                    {
                        TranslatorApp.SelfTestMain();
                        return;
                    }
                    if (string.Equals(a, "--allow-multiple", StringComparison.OrdinalIgnoreCase))
                    {
                        allowMultiple = true;
                    }
                }
            }

            BootMode = AutoStart.LaunchArgIsBoot(args);

            try
            {
                try
                {
                    _alreadyRunningSignal = new EventWaitHandle(false, EventResetMode.AutoReset, SignalName);
                }
                catch { _alreadyRunningSignal = null; }

                bool created;
                using (var mutex = new Mutex(true, "HoverTranslate.SingleInstance.Mutex", out created))
                {
                    if (!created && !allowMultiple)
                    {
                        // 已经被自启拉起来的时候用户又点了图标：叫醒那一份给个提示，
                        // 否则双击没反应，看起来就像程序没启动。
                        try { if (_alreadyRunningSignal != null) _alreadyRunningSignal.Set(); } catch { }
                        return;
                    }
                    Native.EnablePerMonitorDpi();
                    var app = new TranslatorApp();
                    app.DispatcherUnhandledException += delegate(object s, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
                    {
                        AppConfig.Log("UI EX: " + e.Exception.GetType().Name + " " + e.Exception.Message + "\n" + e.Exception.StackTrace);
                        e.Handled = true;
                    };
                    AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
                    {
                        var ex = e.ExceptionObject as Exception;
                        AppConfig.Log("APP EX: " + (ex == null ? "unknown" : ex.GetType().Name + " " + ex.Message + "\n" + ex.StackTrace));
                    };
                    app.Run();
                }
            }
            catch (Exception ex)
            {
                AppConfig.Log("MAIN EX: " + ex.GetType().Name + " " + ex.Message + "\n" + ex.StackTrace);
            }
        }
        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            ShutdownMode = ShutdownMode.OnExplicitShutdown;

            AppConfig.Log("OnStartup begin");
            UserDict.Load();
            _cfg = AppConfig.Load();
            _cfg.Normalize();
            Terminology.SetDomains(SplitKeys(_cfg.Industries));
            _service = new TranslationService();

            // 开机自启以配置为准：配置说开着，注册项被清掉或用旧路径，这里补回来。
            try
            {
                if (!Headless && AutoStart.Ensure(_cfg.AutoStart))
                {
                    AppConfig.Log("autostart 校准完成 -> " + AutoStart.State());
                }
            }
            catch (Exception ex) { AppConfig.Log("autostart ensure: " + ex.Message); }

            _card = new CardWindow();
            _card.QuietMode = _cfg.QuietMode;
            _card.CardAnchor = _cfg.CardAnchor;
            _card.AutoDimEnabled = _cfg.AutoDim;
            _card.LiftLines = _cfg.LiftLines;
            _card.ApplyTheme(_cfg.DarkTheme, _cfg.FontSize);
            AppConfig.Log("card ok");

            InstallShell();

            _selTimer = new DispatcherTimer(DispatcherPriority.Background);
            _selTimer.Interval = TimeSpan.FromMilliseconds(450);
            _selTimer.Tick += OnSelectionSettled;

            _timer = new DispatcherTimer(DispatcherPriority.Background);
            _timer.Interval = TimeSpan.FromMilliseconds(80);
            _timer.Tick += OnTick;
            _timer.Start();

            AppConfig.Log("started dir=" + _cfg.Direction + " hover=" + _cfg.HoverEnabled + " delay=" + _cfg.HoverDelayMs);

            WatchSecondInstance();
        }

        /// <summary>
        /// 已被自启拉起来的实例在跑，用户又点了图标：给个提示，别让人觉得没反应。
        /// </summary>
        private void WatchSecondInstance()
        {
            if (_alreadyRunningSignal == null) return;
            try
            {
                var t = new Thread(delegate()
                {
                    while (true)
                    {
                        try
                        {
                            if (!_alreadyRunningSignal.WaitOne(Timeout.Infinite)) continue;
                            Dispatcher.BeginInvoke(new Action(delegate
                            {
                                ShowToast("悬停翻译已经在运行，图标在右下角 ^ 里");
                            }));
                        }
                        catch { return; }
                    }
                });
                t.IsBackground = true;
                t.Start();
            }
            catch (Exception ex) { AppConfig.Log("watch second: " + ex.Message); }
        }

        /// <summary>
        /// 挂托盘和全局热键。开机自启时桌面还没铺好，马上建托盘容易建出一个不显示的图标，
        /// 所以自启这条路推迟几秒再挂。
        /// </summary>
        private void InstallShell()
        {
            if (BootMode)
            {
                AppConfig.Log("boot mode: 推迟 5 秒挂托盘 exe=" + AutoStart.ExePath() + " autostart=" + AutoStart.State());
                var bootTimer = new DispatcherTimer();
                bootTimer.Interval = TimeSpan.FromSeconds(5);
                bootTimer.Tick += delegate
                {
                    bootTimer.Stop();
                    MountShell("boot");
                };
                bootTimer.Start();
                return;
            }
            MountShell("run");
        }

        private void MountShell(string tag)
        {
            try { SetupTray(); AppConfig.Log("tray ok (" + tag + ")"); }
            catch (Exception ex) { AppConfig.Log("tray fail (" + tag + "): " + ex.Message + "\n" + ex.StackTrace); }

            try { SetupHotkeys(); AppConfig.Log("hotkeys ok (" + tag + ")"); }
            catch (Exception ex) { AppConfig.Log("hotkeys fail (" + tag + "): " + ex.Message + "\n" + ex.StackTrace); }
        }

        // ---------------- 托盘 ----------------

        private void SetupTray()
        {
            if (_tray != null) return;
            _tray = new Forms.NotifyIcon();
            _tray.Icon = Native.BuildTrayIcon(_cfg.DarkTheme);
            _tray.Text = "悬停翻译 · 鼠标停在文字上即出译文";
            _tray.Visible = !Headless;

            _menu = new Forms.ContextMenuStrip();
            _menu.ShowImageMargin = false;
            // 勾选标记要占左边这一条，关掉图标栏时得单独把 check margin 打开，
            // 否则 Checked 明明是 true，菜单上却一个勾都看不见。
            _menu.ShowCheckMargin = true;
            _menu.ShowItemToolTips = true;
            // 展开菜单前先按配置刷新勾选，并把卡片收掉：卡片是置顶窗口，
            // 停在托盘附近时会挡住弹出菜单，点上去像是开关失灵。
            _menu.Opening += delegate
            {
                try { _card.HideCard(true); } catch { }
                SyncMenu();
            };

            _miHover = new Forms.ToolStripMenuItem("悬停翻译", null, delegate { ToggleHover(); });

            var targetMenu = new Forms.ToolStripMenuItem("翻译目标");
            _miTargetZh = new Forms.ToolStripMenuItem("译成中文（只在非中文上翻译）", null, delegate { SetTargetLang("zh"); });
            _miTargetEn = new Forms.ToolStripMenuItem("译成英文（只在中文上翻译）", null, delegate { SetTargetLang("en"); });
            _miTargetBoth = new Forms.ToolStripMenuItem("双向都翻", null, delegate { SetTargetLang("both"); });
            targetMenu.DropDownItems.Add(_miTargetZh);
            targetMenu.DropDownItems.Add(_miTargetEn);
            targetMenu.DropDownItems.Add(new Forms.ToolStripSeparator());
            targetMenu.DropDownItems.Add(_miTargetBoth);

            var indMenu = new Forms.ToolStripMenuItem("行业 / 岗位词库");
            _indMenu = indMenu;
            BuildIndustryMenu();

            var posMenu = new Forms.ToolStripMenuItem("卡片位置");
            _miAnchorMouse = new Forms.ToolStripMenuItem("鼠标左上方（不挡下文）", null, delegate { SetAnchor(0); });
            _miAnchorRight = new Forms.ToolStripMenuItem("鼠标右侧", null, delegate { SetAnchor(1); });
            _miAnchorCorner = new Forms.ToolStripMenuItem("固定右下角", null, delegate { SetAnchor(2); });
            posMenu.DropDownItems.Add(_miAnchorMouse);
            posMenu.DropDownItems.Add(_miAnchorRight);
            posMenu.DropDownItems.Add(_miAnchorCorner);
            posMenu.DropDownItems.Add(new Forms.ToolStripSeparator());
            foreach (int lines in new int[] { 0, 1, 2 })
            {
                int n = lines;
                var item = new Forms.ToolStripMenuItem("上方多让 " + n + " 行", null, delegate { SetLift(n); });
                _miLift[n] = item;
                posMenu.DropDownItems.Add(item);
            }

            var speedMenu = new Forms.ToolStripMenuItem("触发速度");
            int[] speeds = new int[] { 150, 220, 380 };
            string[] speedNames = new string[] { "快（150 毫秒）", "标准（220 毫秒）", "慢（380 毫秒）" };
            for (int si = 0; si < speeds.Length; si++)
            {
                int ms = speeds[si];
                var item = new Forms.ToolStripMenuItem(speedNames[si], null, delegate { SetDelay(ms); });
                _miDelay[ms] = item;
                speedMenu.DropDownItems.Add(item);
            }

            var themeMenu = new Forms.ToolStripMenuItem("外观");
            _miDark = new Forms.ToolStripMenuItem("深色卡片", null, delegate { ToggleTheme(); });
            _miFontBig = new Forms.ToolStripMenuItem("大字号", null, delegate { SetFont(17); });
            _miFontMid = new Forms.ToolStripMenuItem("中字号", null, delegate { SetFont(15); });
            _miFontSmall = new Forms.ToolStripMenuItem("小字号", null, delegate { SetFont(13); });
            _miShowSrc = new Forms.ToolStripMenuItem("显示原文", null, delegate { ToggleSource(); });
            _miQuiet = new Forms.ToolStripMenuItem("低调样式", null, delegate { ToggleQuiet(); });
            _miAutoDim = new Forms.ToolStripMenuItem("闲置自动变淡", null, delegate { ToggleAutoDim(); });
            _miSel = new Forms.ToolStripMenuItem("选中即解释", null, delegate { ToggleSelectionExplain(); });
            themeMenu.DropDownItems.Add(_miDark);
            themeMenu.DropDownItems.Add(new Forms.ToolStripSeparator());
            themeMenu.DropDownItems.Add(_miFontBig);
            themeMenu.DropDownItems.Add(_miFontMid);
            themeMenu.DropDownItems.Add(_miFontSmall);
            themeMenu.DropDownItems.Add(new Forms.ToolStripSeparator());
            themeMenu.DropDownItems.Add(_miShowSrc);
            themeMenu.DropDownItems.Add(_miQuiet);
            themeMenu.DropDownItems.Add(_miAutoDim);
            themeMenu.DropDownItems.Add(_miSel);

            _miAutoStart = new Forms.ToolStripMenuItem("开机自动启动", null, delegate { ToggleAutoStart(); });
            _miAutoStartDiag = new Forms.ToolStripMenuItem("自启状态检查…", null, delegate { ShowAutoStartDiag(); });

            var miOpenCfg = new Forms.ToolStripMenuItem("打开配置文件", null, delegate
            {
                try { Process.Start("explorer.exe", "/select,\"" + AppConfig.ConfigPath + "\""); } catch { }
            });

            var miHelp = new Forms.ToolStripMenuItem("快捷键说明", null, delegate
            {
                MessageBox.Show(
                    "鼠标停在需要翻译的文字上约 " + _cfg.HoverDelayMs + " 毫秒，自动弹出译文。\n\n" +
                    "Ctrl+Alt+T   立即翻译光标处的文字（取不到则翻剪贴板）\n" +
                    "Ctrl+Alt+D   切换翻译目标（中文 / 英文 / 双向）\n" +
                    "Ctrl+Alt+H   暂停或恢复悬停翻译\n\n" +
                    "「翻译目标」决定什么情况才翻译：译成中文时，鼠标停在中文上不会弹卡片。\n" +
                    "一句话里中英混排时，只翻非目标语言的部分。\n\n" +
                    "「行业词库」选中自己那一行后，该行业的行话优先解释，选中文字也能用。\n\n" +
                    "卡片：按住左键可拖动，右键复制译文，右上角 × 关闭。",
                    "悬停翻译",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            });

            var miExit = new Forms.ToolStripMenuItem("退出", null, delegate { ExitApp(); });

            _menu.Items.Add(_miHover);
            _menu.Items.Add(new Forms.ToolStripSeparator());
            _menu.Items.Add(targetMenu);
            _menu.Items.Add(indMenu);
            _menu.Items.Add(posMenu);
            _menu.Items.Add(speedMenu);
            _menu.Items.Add(themeMenu);
            _menu.Items.Add(_miAutoStart);
            _menu.Items.Add(_miAutoStartDiag);
            _menu.Items.Add(new Forms.ToolStripSeparator());
            _menu.Items.Add(miOpenCfg);
            _menu.Items.Add(miHelp);
            _menu.Items.Add(new Forms.ToolStripSeparator());
            _menu.Items.Add(miExit);

            _tray.ContextMenuStrip = _menu;
            _tray.DoubleClick += delegate { ToggleHover(); };
            SyncMenu();
        }

        /// <summary>
        /// 菜单勾选状态的唯一出口：每次改过配置都调它，菜单展开时也调一遍。
        /// 以前有几个开关只在创建时设了一次 Checked，点完看不到状态变化，像是没生效。
        /// </summary>
        private void SyncMenu()
        {
            if (_cfg == null) return;

            if (_miHover != null) _miHover.Checked = _cfg.HoverEnabled;
            if (_miDark != null) _miDark.Checked = _cfg.DarkTheme;
            if (_miShowSrc != null) _miShowSrc.Checked = _cfg.ShowOriginal;
            if (_miQuiet != null) _miQuiet.Checked = _cfg.QuietMode;
            if (_miAutoDim != null) _miAutoDim.Checked = _cfg.AutoDim;
            if (_miSel != null) _miSel.Checked = _cfg.SelectionExplain;
            if (_miAutoStart != null)
            {
                // 勾选看真实状态：被系统禁用的启动项不该显示成开着，否则用户以为它是好的。
                AutoStartState st = AutoStart.State();
                _miAutoStart.Checked = st == AutoStartState.On || AutoStart.StartupShortcutExists();
                _miAutoStart.ToolTipText = AutoStart.StateText(st);
            }

            if (_miDelay.Count > 0)
            {
                foreach (var kv in _miDelay)
                {
                    kv.Value.Checked = Math.Abs(kv.Key - _cfg.HoverDelayMs) < 30;
                }
            }

            if (_miTargetZh != null)
            {
                _miTargetZh.Checked = _cfg.TargetLang == "zh";
                _miTargetEn.Checked = _cfg.TargetLang == "en";
                _miTargetBoth.Checked = _cfg.TargetLang == "both";
            }

            if (_miAnchorMouse != null)
            {
                _miAnchorMouse.Checked = _cfg.CardAnchor == 0;
                _miAnchorRight.Checked = _cfg.CardAnchor == 1;
                _miAnchorCorner.Checked = _cfg.CardAnchor == 2;
            }

            if (_miFontBig != null)
            {
                _miFontBig.Checked = Math.Abs(_cfg.FontSize - 17) < 0.5;
                _miFontMid.Checked = Math.Abs(_cfg.FontSize - 15) < 0.5;
                _miFontSmall.Checked = Math.Abs(_cfg.FontSize - 13) < 0.5;
            }

            foreach (var pair in _miLift)
            {
                pair.Value.Checked = pair.Key == _cfg.LiftLines;
            }

            foreach (var pair in _miIndustry)
            {
                string key = pair.Key;
                bool on;
                if (key == "auto")
                {
                    on = string.IsNullOrEmpty(_cfg.Industries);
                }
                else
                {
                    on = Array.IndexOf(SplitKeys(_cfg.Industries), key) >= 0;
                }
                pair.Value.Checked = on;
            }
        }

        private void SetTargetLang(string lang)
        {
            _cfg.TargetLang = lang;
            _cfg.Save();
            SyncMenu();
            AppConfig.Log("menu target -> " + lang);
            ShowToast(lang == "zh" ? "译成中文 · 中文不再触发" : (lang == "en" ? "译成英文 · 英文不再触发" : "双向都翻"));
        }

        /// <summary>配置里的多选串拆成数组。</summary>
        private static string[] SplitKeys(string csv)
        {
            if (string.IsNullOrEmpty(csv)) return new string[0];
            return csv.Split(new char[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
        }

        /// <summary>当前选中的行业/岗位列表（可变副本）。</summary>
        private List<string> SelectedKeys()
        {
            var list = new List<string>();
            foreach (string k in SplitKeys(_cfg.Industries))
            {
                string key = k.Trim();
                if (key.Length > 0 && !list.Contains(key)) list.Add(key);
            }
            return list;
        }

        /// <summary>把多选结果写进配置、匹配引擎和菜单，一处改三处同步。</summary>
        private void ApplyIndustrySelection()
        {
            _cfg.Industries = string.Join(",", SelectedKeys().ToArray());
            _cfg.Normalize();
            _cfg.Save();
            Terminology.SetDomains(SplitKeys(_cfg.Industries));
            SyncMenu();
            AppConfig.Log("menu industry -> [" + _cfg.Industries + "] (词库共 " + Terminology.TotalCount + " 条)");
            ShowToast("词库：" + DescribeIndustry());
        }

        /// <summary>点一下切换这个行业/岗位选没选中，菜单不关，可以连着选几个。</summary>
        private void ToggleIndustry(string key)
        {
            if (!IndustryTerms.IsKnownAny(key)) return;
            var keys = SelectedKeys();
            if (keys.Contains(key)) keys.Remove(key);
            else keys.Add(key);
            _cfg.Industries = string.Join(",", keys.ToArray());
            ApplyIndustrySelection();
        }

        private void ClearIndustry()
        {
            _cfg.Industries = "";
            ApplyIndustrySelection();
        }

        private string DescribeIndustry()
        {
            string[] keys = SplitKeys(_cfg.Industries);
            if (keys.Length == 0) return "全部行业与岗位";
            if (keys.Length == 1) return IndustryTerms.LabelAny(keys[0]);
            if (keys.Length == 2) return IndustryTerms.LabelAny(keys[0]) + " + " + IndustryTerms.LabelAny(keys[1]);
            return IndustryTerms.LabelAny(keys[0]) + " 等 " + keys.Length + " 项";
        }

        /// <summary>兼容旧的单选调用：设成一个就等于只选它。</summary>
        private void SetIndustry(string key)
        {
            if (key == "auto" || string.IsNullOrEmpty(key))
            {
                ClearIndustry();
                return;
            }
            if (!IndustryTerms.IsKnownAny(key)) return;
            _cfg.Industries = key;
            ApplyIndustrySelection();
        }

        /// <summary>重建「行业词库」子菜单：内置行业 + 用户自己加的行业/岗位 + 管理入口。</summary>
        private void BuildIndustryMenu()
        {
            if (_indMenu == null) return;

            _indMenu.DropDownItems.Clear();
            _miIndustry.Clear();

            // 行业和岗位加起来二十多项，一次全铺开太长，拆成两个二级菜单，点开哪组看哪组
            var autoItem = new Forms.ToolStripMenuItem("全部行业与岗位（不偏向）", null, delegate { ClearIndustry(); });
            _miIndustry["auto"] = autoItem;
            _indMenu.DropDownItems.Add(autoItem);

            var indGroup = new Forms.ToolStripMenuItem("行业");
            var postGroup = new Forms.ToolStripMenuItem("岗位");
            // 多选：点一项菜单别关，可以接着点下一个
            indGroup.DropDown.AutoClose = false;
            postGroup.DropDown.AutoClose = false;

            foreach (string[] domain in IndustryTerms.AllDomains())
            {
                string key = domain[0];
                if (key == "auto") continue;
                var item = new Forms.ToolStripMenuItem(domain[1], null, delegate { ToggleIndustry(key); });
                item.CheckOnClick = false;
                _miIndustry[key] = item;
                if (key.StartsWith("post-", StringComparison.Ordinal)) postGroup.DropDownItems.Add(item);
                else indGroup.DropDownItems.Add(item);
            }

            _indMenu.DropDownItems.Add(indGroup);
            _indMenu.DropDownItems.Add(postGroup);

            _indMenu.DropDownItems.Add(new Forms.ToolStripSeparator());
            _indMenu.DropDownItems.Add(new Forms.ToolStripMenuItem("新增行业 / 岗位…", null, delegate { AddIndustryInteractive(); }));
            _indMenu.DropDownItems.Add(new Forms.ToolStripMenuItem("给当前行业加词条…", null, delegate { AddTermInteractive(); }));
            _indMenu.DropDownItems.Add(new Forms.ToolStripMenuItem("打开自定义词库文件", null, delegate { OpenUserDict(); }));
            SyncMenu();
        }

        private void AddIndustryInteractive()
        {
            string[] r = Prompt.Ask("新增行业 / 岗位",
                new string[] { "名称（行业或岗位，如：粮食加工、护士、育儿嫂）" },
                new string[] { "" },
                "加完之后它会出现在「行业词库」里，选中它就能继续给它加词条。");
            if (r == null) return;

            string label = (r[0] ?? "").Trim();
            string key = UserDict.AddIndustry(label);
            if (string.IsNullOrEmpty(key)) { ShowToast("名称没填，未添加"); return; }

            Terminology.Invalidate();
            BuildIndustryMenu();
            SetIndustry(key);
            AppConfig.Log("industry add -> " + key + " label=" + label);
        }

        private void AddTermInteractive()
        {
            if (string.IsNullOrEmpty(_cfg.Industry) || _cfg.Industry == "auto")
            {
                ShowToast("先在「行业词库」里选一个行业，再加词条");
                return;
            }

            string label = IndustryTerms.LabelAny(_cfg.Industry);
            string[] r = Prompt.Ask("添加词条 · " + label,
                new string[]
                {
                    "术语 / 黑话 / 专有名词",
                    "别名（可空，多个用 | 分隔）",
                    "一句话解释（写给不懂这行的人）",
                    "生活里的比方（可空）"
                },
                new string[] { "", "", "", "" },
                "解释按「一句话说清是什么 + 打个比方」写，不要用术语解释术语。");
            if (r == null) return;

            string name = (r[0] ?? "").Trim();
            string def = (r[2] ?? "").Trim();
            if (name.Length < 2) { ShowToast("术语名称太短，至少 2 个字"); return; }
            if (def.Length == 0) { ShowToast("还没写解释，词条没有保存"); return; }

            UserDict.AddTerm(new UserTerm
            {
                i = _cfg.Industry,
                n = name,
                a = (r[1] ?? "").Trim(),
                d = def,
                x = (r[3] ?? "").Trim()
            });
            Terminology.Invalidate();
            AppConfig.Log("term add -> " + name + " @" + _cfg.Industry + "，词库合计 " + Terminology.TotalCount + " 条");
            SetIndustry(_cfg.Industry);
            ShowToast("已加入「" + label + "」：" + name);
        }

        private void OpenUserDict()
        {
            try
            {
                string path = File.Exists(UserDict.TermsPath) ? UserDict.TermsPath : AppConfig.ConfigPath;
                Process.Start("explorer.exe", "/select,\"" + path + "\"");
            }
            catch { }
        }

        private void SetDelay(int ms)
        {
            _cfg.HoverDelayMs = Math.Max(120, Math.Min(2000, ms));
            _cfg.Save();
            SyncMenu();
            ShowToast("触发速度：" + _cfg.HoverDelayMs + " 毫秒");
            AppConfig.Log("menu delay -> " + _cfg.HoverDelayMs);
        }

        private void SetAnchor(int mode)
        {
            _cfg.CardAnchor = mode;
            _cfg.Save();
            _card.CardAnchor = mode;
            SyncMenu();
            AppConfig.Log("menu anchor -> " + mode);
            ShowToast(mode == 0 ? "卡片在鼠标左上方" : (mode == 1 ? "卡片在鼠标右侧" : "卡片固定在右下角"));
        }

        private void SetLift(int lines)
        {
            _cfg.LiftLines = lines < 0 ? 0 : (lines > 4 ? 4 : lines);
            _cfg.Save();
            _card.LiftLines = _cfg.LiftLines;
            SyncMenu();
            AppConfig.Log("menu liftLines -> " + _cfg.LiftLines);
            ShowToast(_cfg.LiftLines == 0 ? "卡片紧贴光标上方" : "卡片上方多让 " + _cfg.LiftLines + " 行");
        }

        private void ToggleHover()
        {
            _cfg.HoverEnabled = !_cfg.HoverEnabled;
            _cfg.Save();
            SyncMenu();
            AppConfig.Log("menu hover -> " + _cfg.HoverEnabled);
            if (!_cfg.HoverEnabled) _card.HideCard(true);
            ShowToast(_cfg.HoverEnabled ? "悬停翻译已开启" : "悬停翻译已暂停");
        }

        private void ToggleTheme()
        {
            _cfg.DarkTheme = !_cfg.DarkTheme;
            _cfg.Save();
            RefreshCardStyle();
            SyncMenu();
            AppConfig.Log("menu theme dark -> " + _cfg.DarkTheme);
            ShowToast(_cfg.DarkTheme ? "深色卡片" : "浅色卡片");
        }

        private void ToggleSource()
        {
            _cfg.ShowOriginal = !_cfg.ShowOriginal;
            _cfg.Save();
            SyncMenu();
            AppConfig.Log("menu showSource -> " + _cfg.ShowOriginal);
            ShowToast(_cfg.ShowOriginal ? "卡片显示原文" : "卡片隐藏原文");
        }

        private void ToggleQuiet()
        {
            _cfg.QuietMode = !_cfg.QuietMode;
            _cfg.Save();
            RefreshCardStyle();
            SyncMenu();
            AppConfig.Log("menu quiet -> " + _cfg.QuietMode);
            ShowToast(_cfg.QuietMode ? "低调样式 · 更透" : "标准样式 · 更实");
        }

        private void ToggleSelectionExplain()
        {
            _cfg.SelectionExplain = !_cfg.SelectionExplain;
            _cfg.Save();
            SyncMenu();
            if (!_cfg.SelectionExplain)
            {
                // 关掉就把排队中的解释也取消，否则还会弹最后一次
                _selTimer.Stop();
                _lastSelection = null;
            }
            AppConfig.Log("menu selectionExplain -> " + _cfg.SelectionExplain);
            ShowToast(_cfg.SelectionExplain ? "选中文字就会解释" : "已关闭选中即解释");
        }

        private void ToggleAutoDim()
        {
            _cfg.AutoDim = !_cfg.AutoDim;
            _cfg.Save();
            _card.AutoDimEnabled = _cfg.AutoDim;
            SyncMenu();
            if (!_cfg.AutoDim)
            {
                // 关掉时把已经压暗的卡片恢复，不然看上去像没生效
                _card.SetDim(false);
            }
            else
            {
                ScheduleAutoDim();
            }
            AppConfig.Log("menu autoDim -> " + _cfg.AutoDim);
            ShowToast(_cfg.AutoDim ? "闲置自动变淡" : "常亮显示");
        }

        private void RefreshCardStyle()
        {
            _card.QuietMode = _cfg.QuietMode;
            _card.CardAnchor = _cfg.CardAnchor;
            _card.AutoDimEnabled = _cfg.AutoDim;
            _card.LiftLines = _cfg.LiftLines;
            _card.ApplyTheme(_cfg.DarkTheme, _cfg.FontSize);
        }

        private void SetFont(double size)
        {
            _cfg.FontSize = size;
            _cfg.Save();
            RefreshCardStyle();
            SyncMenu();
            AppConfig.Log("menu fontSize -> " + size);
            ShowToast("字号 " + (int)size);
        }

        /// <summary>开关操作的可见反馈。位置跟着当前鼠标走，不然会出现在上一次取词的地方。</summary>
        private void ShowToast(string text)
        {
            AppConfig.Log("toast: " + text);
            if (Headless) return;
            try
            {
                POINT p = Native.CursorPos();
                _card.ShowMessageAt(text, "", p.X, p.Y);
                if (_card.IsVisible)
                {
                    var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1000) };
                    t.Tick += delegate { t.Stop(); _card.HideCard(false); };
                    t.Start();
                }
            }
            catch (Exception ex) { AppConfig.Log("toast fail: " + ex.Message); }
        }

        // ---------------- 开机自启 ----------------

        private void ToggleAutoStart()
        {
            AutoStartState st = AutoStart.State();
            bool registered = st == AutoStartState.On || AutoStart.StartupShortcutExists();

            if (!registered)
            {
                string note;
                bool ok = AutoStart.Enable(out note);
                _cfg.AutoStart = true;
                _cfg.Save();
                SyncMenu();
                AppConfig.Log("menu autostart -> " + AutoStart.State() + (note.Length > 0 ? " (" + note + ")" : ""));

                if (ok) ShowToast("已开启开机自启");
                else
                {
                    MessageBox.Show(
                        "自启没写成功。\n\n" + AutoStart.Diag() +
                        "\n如果是安全软件拦了注册表，把它加进信任列表后再点一次。",
                        "悬停翻译", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
            else
            {
                AutoStart.Disable();
                _cfg.AutoStart = false;
                _cfg.Save();
                SyncMenu();
                AppConfig.Log("menu autostart -> off");
                ShowToast("已关闭开机自启");
            }
        }

        /// <summary>
        /// 自启失效时给用户看的东西：到底卡在哪一环，能不能就地重写。
        /// </summary>
        private void ShowAutoStartDiag()
        {
            try
            {
                var r = MessageBox.Show(
                    AutoStart.Diag() + "\n要现在重新写入一次自启吗？",
                    "开机自启检查", MessageBoxButton.YesNo, MessageBoxImage.Information);

                if (r != MessageBoxResult.Yes) return;

                string note;
                bool ok = AutoStart.Enable(out note);
                _cfg.AutoStart = true;
                _cfg.Save();
                SyncMenu();
                AppConfig.Log("diag autostart rewrite ok=" + ok + " " + note);

                MessageBox.Show(
                    ok ? "已重新写入。\n\n" + AutoStart.Diag()
                       : "还是没写成功：" + note + "\n\n" + AutoStart.Diag(),
                    "开机自启检查", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex) { AppConfig.Log("autostart diag: " + ex.Message); }
        }

        // ---------------- 热键 ----------------

        private void SetupHotkeys()
        {
            var p = new HwndSourceParameters("HoverTranslateHotkeyHost");
            p.Width = 0;
            p.Height = 0;
            p.WindowStyle = 0;
            p.ExtendedWindowStyle = 0;
            p.ParentWindow = IntPtr.Zero;

            _hotkeyHost = new HwndSource(p);
            _hotkeyHost.AddHook(WndProc);

            IntPtr h = _hotkeyHost.Handle;
            Native.RegisterHotKey(h, HOTKEY_TRANSLATE, Native.MOD_CONTROL | Native.MOD_ALT, 0x54); // T
            Native.RegisterHotKey(h, HOTKEY_SWITCH, Native.MOD_CONTROL | Native.MOD_ALT, 0x44);    // D
            Native.RegisterHotKey(h, HOTKEY_TOGGLE, Native.MOD_CONTROL | Native.MOD_ALT, 0x48);    // H
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == Native.WM_HOTKEY)
            {
                int id = wParam.ToInt32();
                if (id == HOTKEY_TRANSLATE) { handled = true; TranslateNow(); }
                else if (id == HOTKEY_SWITCH) { handled = true; CycleDirection(); }
                else if (id == HOTKEY_TOGGLE) { handled = true; ToggleHover(); }
            }
            return IntPtr.Zero;
        }

        private void CycleDirection()
        {
            string[] order = { "zh", "en", "both" };
            int idx = Array.IndexOf(order, _cfg.TargetLang);
            if (idx < 0) idx = 0;
            SetTargetLang(order[(idx + 1) % order.Length]);
        }

        private void TranslateNow()
        {
            POINT p = Native.CursorPos();
            Trigger(p, true);
        }

        // ---------------- 悬停主循环 ----------------

        private int _tickCount;

        private void OnTick(object sender, EventArgs e)
        {
            try
            {
                _tickCount++;

                // 每 4 个 tick（约 440ms）探一次选区，放后台线程，别卡 UI
                if (_cfg.SelectionExplain && _tickCount % 4 == 0 && !_selProbeBusy)
                {
                    _selProbeBusy = true;
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        string sel = null;
                        try { sel = TextGrabber.GetSelectedText(); }
                        catch { }
                        Dispatcher.BeginInvoke(new Action(delegate
                        {
                            _selProbeBusy = false;
                            HandleSelectionProbe(sel);
                        }));
                    });
                }

                POINT p = Native.CursorPos();

                if (p.X != _lastPos.X || p.Y != _lastPos.Y)
                {
                    _lastPos = p;
                    _stillSince = DateTime.UtcNow;
                    AutoDismissIfFar(p);
                    return;
                }


                if (!_cfg.HoverEnabled) return;
                if (_busy) return;
                if (_explainingSelection) return;
                if (DateTime.UtcNow < _suppressHoverUntil) return;
                if (_card.IsVisible && _card.ContainsCursor(p.X, p.Y)) return;

                double still = (DateTime.UtcNow - _stillSince).TotalMilliseconds;
                if (still < _cfg.HoverDelayMs) return;

                long dx = (long)p.X - _lastTrigger.X;
                long dy = (long)p.Y - _lastTrigger.Y;
                if (dx * dx + dy * dy < 16) return;

                Trigger(p, false);
            }
            catch (Exception ex)
            {
                AppConfig.Log("tick: " + ex.Message);
            }
        }

        /// <summary>鼠标离开原取词位置较远时，卡片自动淡出。</summary>
        /// <summary>窗口标题和软件名不是待翻译内容。</summary>
        private static bool IsWindowTitle(string text, string winTitle)
        {
            if (string.IsNullOrEmpty(text)) return true;
            if (string.IsNullOrEmpty(winTitle)) return false;
            string a = text.Trim();
            string b = winTitle.Trim();
            if (a.Length == 0 || b.Length == 0) return false;
            if (a == b) return true;
            if (b.StartsWith(a, StringComparison.Ordinal) && a.Length > b.Length - 8) return true;
            return false;
        }

        private void AutoDismissIfFar(POINT p)
        {
            if (!_card.IsVisible) return;
            if ((DateTime.UtcNow - _cardShownAt).TotalMilliseconds < 1200) return;
            if (_card.ContainsCursor(p.X, p.Y)) return;

            long dx = (long)p.X - _lastTrigger.X;
            long dy = (long)p.Y - _lastTrigger.Y;
            if (dx * dx + dy * dy <= 90L * 90L) return;

            _card.HideCard(false);
        }

        private void Trigger(POINT p, bool manual)
        {

            _busy = true;
            _lastTrigger = p;
            int req = ++_requestId;
            int maxLen = _cfg.MaxTextLength;

            // 先把卡片亮出来，再干活。取词和翻译都可能要几百毫秒，
            // 之前这段时间屏幕上什么都没有，用户以为程序没反应。
            try
            {
                _card.CardAnchor = _cfg.CardAnchor;
                _cardShownAt = DateTime.UtcNow;
                // Tag 清掉：不清的话，「同一段文字不重复弹」那条规则会让新卡片停在「取词中…」
                _card.Tag = null;
                _card.ShowPending(p.X, p.Y, "取词中…");
            }
            catch (Exception ex) { AppConfig.Log("pending card: " + ex.Message); }

            // 目标应用的 UIA 偶尔会卡住不返回，后台线程就一直等。
            // 三秒还没结果就把「取词中」收掉，别让卡片一直挂着。
            StartPendingWatch(req);

            ThreadPool.QueueUserWorkItem(delegate
            {
                GrabResult g = null;
                string winTitle = Native.WindowTitleAt(p.X, p.Y);
                var sw = Stopwatch.StartNew();

                // 浏览器等应用的可访问性树是惰性构建的：首次询问常返回容器或失败，
                // 重试一次即可拿到真实文本节点。间隔压到 70ms，别让用户干等。
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    try { g = TextGrabber.Grab(p.X, p.Y, maxLen); }
                    catch (Exception ex) { AppConfig.Log("grab thread: " + ex.Message); }

                    if (g != null && g.Found && TextShape.Worth(g.Text) && !IsWindowTitle(g.Text, winTitle)) break;
                    if (attempt == 0) Thread.Sleep(70);
                }

                sw.Stop();
                if (sw.ElapsedMilliseconds > 700) AppConfig.Log("grab slow: " + sw.ElapsedMilliseconds + "ms");

                Dispatcher.BeginInvoke(new Action(delegate
                {
                    _busy = false;
                    StopPendingWatch();
                    if (req != _requestId) return;
                    HandleGrab(g, p, manual, winTitle);
                }));
            });
        }

        private void StartPendingWatch(int req)
        {
            _pendingReq = req;
            if (_pendingWatch == null)
            {
                _pendingWatch = new DispatcherTimer(DispatcherPriority.Background);
                _pendingWatch.Interval = TimeSpan.FromSeconds(4);
                _pendingWatch.Tick += OnPendingWatchTimeout;
            }
            _pendingWatch.Stop();
            _pendingWatch.Start();
        }

        private void StopPendingWatch()
        {
            if (_pendingWatch != null) _pendingWatch.Stop();
        }

        private void OnPendingWatchTimeout(object sender, EventArgs e)
        {
            _pendingWatch.Stop();
            if (!_busy || _pendingReq != _requestId) return;

            // 取词线程还卡在系统调用里，先把界面放开，别让整条链路僵住
            _busy = false;
            AppConfig.Log("grab timeout: 3 秒没取到文字，放弃本次");
            _card.Tag = null;
            _card.ShowMessage("这个位置取不到文字", "换个位置停一下，或选中文字后按 " + _cfg.HotkeyTranslate);
            AutoHide(1600);
        }

        private void HandleGrab(GrabResult g, POINT p, bool manual, string winTitle)
        {
            string text = null;

            if (g != null && g.Found && TextShape.Worth(g.Text) && !IsWindowTitle(g.Text, winTitle))
            {
                text = g.Text;
            }
            else if (manual)
            {
                try
                {
                    if (Clipboard.ContainsText())
                    {
                        string cb = Clipboard.GetText();
                        if (TextShape.Worth(cb)) text = TextShape.Clean(cb, _cfg.MaxTextLength);
                    }
                }
                catch { }
            }

            if (string.IsNullOrEmpty(text))
            {

                if (manual)
                {
                    _card.ShowMessage("光标下没有取到文字", "把鼠标放到文字上，或先选中文字再按快捷键");
                    AutoHide(1400);
                }
                else
                {
                    // 刚才先占了个「取词中」的位，这里什么都没取到，收掉，别留一张空卡
                    _card.HideCard(false);
                }
                return;
            }

            if (_card.IsVisible && _card.HasResult && _card.Tag as string == text) return;
            _card.Tag = text;
            // 记下取词所在的文本块，卡片摆位时避开
            if (g != null && g.Found) _card.SetAvoidRect(g.Rect);
            else _card.SetAvoidRect(new RECT());

            // 目标语言过滤：整段已经是目标语言时不打扰，直接不弹，顺手把旧卡片收掉
            if (!ShouldTranslateText(text, manual))
            {
                // Tag 要清掉：否则下次停在同一个位置时，上面那行「同一段文字就不重复弹」会把卡片
                // 卡在「取词中…」上不动
                _card.Tag = null;
                if (!manual) _card.HideCard(false);
                return;
            }

            RunTranslate(text, p, false);
        }

        /// <summary>统一的取词/选区展示流程：先占位，再翻译，最后补术语。</summary>
        private void RunTranslate(string text, POINT p, bool useAi, bool explain = false)
        {
            _card.CardAnchor = _cfg.CardAnchor;
            _cardShownAt = DateTime.UtcNow;
            _card.ShowLoading(text, TargetLabel(), p.X, p.Y, _cfg.ShowOriginal);

            int req = _requestId;
            string target = _cfg.TargetLang;

            ThreadPool.QueueUserWorkItem(delegate
            {
                MixedOutcome m = null;
                try { m = _service.TranslateForTarget(text, target, explain); }
                catch (Exception ex) { m = new MixedOutcome { Error = ex.Message }; }

                Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (req != _requestId) return;

                    if (m == null || !m.ShouldShow)
                    {
                        _card.HideCard(true);
                        return;
                    }

                    bool explainOnly = m.ExplainOnly;
                    var r = new TranslationResult
                    {
                        Success = explainOnly || m.Success,
                        Source = m.Source,
                        Target = explainOnly ? "" : m.Target,
                        From = m.From,
                        To = m.To,
                        Engine = explainOnly ? "解释" : m.Engine,
                        Error = m.Error
                    };
                    // 解释模式下原文就是主角，不用等「显示原文」开关
                    _card.ShowResult(r, _cfg.ShowOriginal || explain);
                    _card.ShowTerms(m.Terms);
                    if (explainOnly && m.Terms.Count == 0)
                    {
                        _card.ShowFooterNote(AiExplainer.Available
                            ? "本地词库没命中这些词，正在问模型…"
                            : "本地词库没命中，选中 2~80 个字符更容易解释");
                    }
                    ScheduleAutoDim();
                    if (!_cfg.HoverEnabled) AutoHide(2200);

                    // 本地术语库覆盖不到的，联网让模型用大白话讲一遍
                    if (useAi && m.Terms.Count < 2 && AiExplainer.Available)
                    {
                        string probe = text;
                        ThreadPool.QueueUserWorkItem(delegate
                        {
                            List<Terminology.Term> ai = null;
                            try { ai = AiExplainer.Explain(probe, 2 - m.Terms.Count); }
                            catch { }
                            if (ai == null || ai.Count == 0) return;

                            Dispatcher.BeginInvoke(new Action(delegate
                            {
                                if (req != _requestId) return;
                                var merged = new List<Terminology.Term>(m.Terms);
                                merged.AddRange(ai);
                                _card.ShowTerms(merged);
                            }));
                        });
                    }
                }));
            });
        }

        // ---------- 选中即解释 ----------

        private void HandleSelectionProbe(string sel)
        {
            if (sel == _lastSelection) return;
            _lastSelection = sel;

            if (string.IsNullOrEmpty(sel) || sel.Length < 2 || sel.Length > 80)
            {
                _selTimer.Stop();
                return;
            }

            _selTimer.Stop();
            _selTimer.Start();
        }

        private void OnSelectionSettled(object sender, EventArgs e)
        {
            _selTimer.Stop();
            string text = _lastSelection;
            if (string.IsNullOrEmpty(text) || text.Length < 2) return;
            if (_card.IsVisible && _card.Tag as string == text) return;
            ExplainSelection(text);
        }

        /// <summary>用户主动选中一段内容，就直接解释，不再走语言门槛。</summary>
        private void ExplainSelection(string text)
        {
            _explainingSelection = true;
            _suppressHoverUntil = DateTime.UtcNow.AddSeconds(2.5);

            POINT p = Native.CursorPos();
            // 选区解释没有单行矩形，卡片按鼠标位置摆就行
            _card.SetAvoidRect(new RECT());
            // 锚点跟着本次选区走，否则鼠标一移就被当成「离开取词点」收卡
            _lastTrigger = p;
            _cardShownAt = DateTime.UtcNow;
            _card.Tag = text;
            _requestId++;
            RunTranslate(text, p, true, true);

            var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
            t.Tick += delegate
            {
                t.Stop();
                _explainingSelection = false;
            };
            t.Start();
        }

        /// <summary>结果稳定后把卡片压到背景，避免一直抢注意力；鼠标移上去会恢复。</summary>
        private void ScheduleAutoDim()
        {
            if (!_cfg.AutoDim) return;
            var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2100) };
            t.Tick += delegate
            {
                t.Stop();
                if (_card.IsVisible && _card.HasResult && !_card.IsMouseOver)
                {
                    _card.SetDim(true);
                }
            };
            t.Start();
        }

        /// <summary>整段都已经是目标语言时不翻译；手动快捷键不受限制。</summary>
        private bool ShouldTranslateText(string text, bool manual)
        {
            if (manual) return true;
            // 命中技术术语就值得弹，哪怕整段都是中文、哪怕不需要翻译
            if (Terminology.Match(text, 1).Count > 0) return true;
            if (_cfg.TargetLang == "both") return true;
            bool targetIsCjk = _cfg.TargetLang == "zh";
            return LangSplitter.CountTranslatable(text, targetIsCjk) > 0;
        }

        private string TargetLabel()
        {
            if (_cfg.TargetLang == "both") return "双向";
            return _cfg.TargetLang == "zh" ? "译成中文" : "译成英文";
        }

        private void AutoHide(int ms)
        {
            var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
            t.Tick += (s, e) => { t.Stop(); _card.HideCard(false); };
            t.Start();
        }

        // ---------------- 退出 ----------------

        private void ExitApp()
        {
            try
            {
                IntPtr h = _hotkeyHost == null ? IntPtr.Zero : _hotkeyHost.Handle;
                if (h != IntPtr.Zero)
                {
                    Native.UnregisterHotKey(h, HOTKEY_TRANSLATE);
                    Native.UnregisterHotKey(h, HOTKEY_SWITCH);
                    Native.UnregisterHotKey(h, HOTKEY_TOGGLE);
                }
            }
            catch { }

            try { if (_tray != null) { _tray.Visible = false; _tray.Dispose(); } } catch { }
            _cfg.Save();
            AppConfig.Log("退出");
            Shutdown();
        }
    }
}
