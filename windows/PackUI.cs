using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Button = System.Windows.Controls.Button;
using Brushes = System.Windows.Media.Brushes;
using ComboBox = System.Windows.Controls.ComboBox;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Image = System.Windows.Controls.Image;
using Orientation = System.Windows.Controls.Orientation;
using TextBox = System.Windows.Controls.TextBox;
using Skin = global::Style;

/// Non-locking WPF image cache for pack portraits, thumbs and expression previews.
static class PackImages
{
    static readonly Dictionary<string, BitmapSource> fileCache = new Dictionary<string, BitmapSource>(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<string, BitmapSource> exprCache = new Dictionary<string, BitmapSource>(StringComparer.Ordinal);

    public static BitmapSource FromFile(string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
        lock (fileCache)
        {
            if (fileCache.TryGetValue(path, out var hit)) return hit;
            if (fileCache.Count > 256) fileCache.Clear();
            try
            {
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.UriSource = new Uri(path, UriKind.Absolute);
                bi.EndInit();
                bi.Freeze();
                return fileCache[path] = bi;
            }
            catch (Exception) { return null; }
        }
    }

    public static BitmapSource Portrait(PackCharacter c) => c == null ? null : FromFile(c.ImagePath("portrait"));

    public static BitmapSource DefaultThumb(Skin s, CharacterPack pack)
    {
        if (!s.IsPack || pack == null || !pack.ById.TryGetValue(s.CharacterId, out var c)) return null;
        var def = Skin.ForPack(c, pack);
        if (s.PackExpr != PackExpression.auto || !string.Equals(s.outline, def.outline, StringComparison.OrdinalIgnoreCase) || Math.Abs(s.outlineWidth - def.outlineWidth) > 0.01f)
            return null;
        return FromFile(c.ImagePath("thumb"));
    }

    public static BitmapSource ExpressionHead(Skin s, PackExpression expr, CharacterPack pack)
    {
        if (!s.IsPack || pack == null || expr == PackExpression.auto || !pack.ById.ContainsKey(s.CharacterId)) return null;
        string key = $"{pack.Root}|{s.CharacterId}|{expr}|{s.outline}|{s.outlineWidth:0.##}";
        lock (exprCache)
        {
            if (exprCache.TryGetValue(key, out var hit)) return hit;
            if (exprCache.Count > 120) exprCache.Clear();
            var preview = s.Copy();
            preview.expression = expr.ToString();
            using (var bmp = Still.Head(preview, 92, pack))
            {
                var d = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                try
                {
                    var src = BitmapSource.Create(bmp.Width, bmp.Height, 96, 96, PixelFormats.Pbgra32, null, d.Scan0, d.Stride * d.Height, d.Stride);
                    src.Freeze();
                    return exprCache[key] = src;
                }
                finally { bmp.UnlockBits(d); }
            }
        }
    }

    public static void Clear()
    {
        lock (fileCache) fileCache.Clear();
        lock (exprCache) exprCache.Clear();
    }
}

/// Shared import/switch/remove actions for both Studio window and system tray.
static class PackActions
{
    public static ContextMenu BuildMenu(Window owner, Model model, Action onDone = null)
    {
        var menu = new ContextMenu();
        var zip = new MenuItem { Header = Lang.L("pack.importZip") };
        zip.Click += (o, e) => ImportZipDialog(owner, model, onDone);
        var dir = new MenuItem { Header = Lang.L("pack.importFolder") };
        dir.Click += (o, e) => ChooseFolderDialog(owner, model, onDone);
        menu.Items.Add(zip);
        menu.Items.Add(dir);
        if (model.Pack != null)
        {
            menu.Items.Add(new Separator());
            var rem = new MenuItem { Header = Lang.L("pack.remove") };
            rem.Click += (o, e) => { PackImages.Clear(); model.UnloadPack(); onDone?.Invoke(); };
            menu.Items.Add(rem);
        }
        return menu;
    }

    public static void ImportZipDialog(Window owner, Model model, Action onDone = null)
    {
        var d = new Microsoft.Win32.OpenFileDialog { Title = Lang.L("pack.importZip"), Filter = "Character Pack (*.zip)|*.zip" };
        if ((owner != null ? d.ShowDialog(owner) : d.ShowDialog()) != true) return;
        string path = d.FileName;
        var prevCursor = owner?.Cursor;
        if (owner != null) owner.Cursor = System.Windows.Input.Cursors.Wait;
        Task.Run(() =>
        {
            try { return (pack: CharacterPack.ImportZip(path), err: (Exception)null); }
            catch (Exception e) { return (pack: (CharacterPack)null, err: e); }
        }).ContinueWith(t =>
        {
            var disp = owner?.Dispatcher ?? System.Windows.Application.Current?.Dispatcher;
            void Finish()
            {
                if (owner != null) owner.Cursor = prevCursor;
                if (t.Result.err != null) ShowMsg(owner, Lang.L("pack.bad", "reason", t.Result.err.Message));
                else
                {
                    PackImages.Clear();
                    var loaded = model.LoadPackDirectory(t.Result.pack.Root);
                    onDone?.Invoke();
                    ShowMsg(owner, Lang.L("pack.loaded", "count", loaded.Characters.Length.ToString()));
                }
            }
            if (disp != null) disp.BeginInvoke(new Action(Finish)); else Finish();
        });
    }

    public static void ChooseFolderDialog(Window owner, Model model, Action onDone = null)
    {
        using (var d = new System.Windows.Forms.FolderBrowserDialog { Description = Lang.L("pack.importFolder"), ShowNewFolderButton = false })
        {
            var res = owner != null ? d.ShowDialog(new WinOwner(owner)) : d.ShowDialog();
            if (res != System.Windows.Forms.DialogResult.OK || string.IsNullOrWhiteSpace(d.SelectedPath)) return;
            try
            {
                PackImages.Clear();
                var loaded = model.LoadPackDirectory(d.SelectedPath);
                onDone?.Invoke();
                ShowMsg(owner, Lang.L("pack.loaded", "count", loaded.Characters.Length.ToString()));
            }
            catch (Exception e) { ShowMsg(owner, Lang.L("pack.bad", "reason", e.Message)); }
        }
    }

    static void ShowMsg(Window owner, string msg)
    {
        if (owner != null) MessageBox.Show(owner, msg, "Cat Cursor");
        else MessageBox.Show(msg, "Cat Cursor");
    }

    sealed class WinOwner : System.Windows.Forms.IWin32Window
    {
        readonly Window w;
        public WinOwner(Window w) { this.w = w; }
        public IntPtr Handle => new System.Windows.Interop.WindowInteropHelper(w).Handle;
    }
}

/// Top header capsule button: "Import pack..." when unloaded, or active character badge + "Switch character" when loaded.
static class PackHeaderButton
{
    public static Button Create(Model model, Action onOpenRoster, Action<Button> onOpenImportMenu)
    {
        var b = new Button { Style = Toy.Get("bare"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 10, 0) };
        b.Click += (o, e) =>
        {
            if (model.Pack != null) onOpenRoster();
            else onOpenImportMenu(b);
        };
        b.MouseRightButtonUp += (o, e) => { onOpenImportMenu(b); e.Handled = true; };
        Refresh(b, model);
        return b;
    }

    public static void Refresh(Button b, Model model)
    {
        var pack = model.Pack;
        var s = model.Current;
        PackCharacter current = pack != null && s.IsPack && pack.ById.TryGetValue(s.CharacterId, out var ch) ? ch : null;

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (current != null)
        {
            var img = new Image { Source = PackImages.Portrait(current), Width = 28, Height = 28, Stretch = Stretch.Uniform };
            var circle = new Border { Width = 30, Height = 30, CornerRadius = new CornerRadius(15), Background = Toy.B(current.Color, 0.22), ClipToBounds = true, Margin = new Thickness(0, 0, 8, 0), Child = img };
            row.Children.Add(circle);
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock { Text = Lang.L("sekai.choose"), FontSize = 10, FontWeight = FontWeights.SemiBold, Foreground = Toy.B(Toy.Soft(model)) });
            text.Children.Add(new TextBlock { Text = current.Name, FontSize = 12.5, FontWeight = FontWeights.Bold, Foreground = Toy.B("111111"), MaxWidth = 130, TextTrimming = TextTrimming.CharacterEllipsis });
            row.Children.Add(text);
            row.Children.Add(new TextBlock { Text = "▾", FontSize = 12, FontWeight = FontWeights.Bold, Foreground = Toy.B("111111"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) });
        }
        else if (pack != null)
        {
            var featured = pack.FeaturedCharacter;
            var img = new Image { Source = PackImages.Portrait(featured), Width = 26, Height = 26, Stretch = Stretch.Uniform };
            var circle = new Border { Width = 28, Height = 28, CornerRadius = new CornerRadius(14), Background = Toy.B(featured.Color, 0.2), ClipToBounds = true, Margin = new Thickness(0, 0, 7, 0), Child = img };
            row.Children.Add(circle);
            row.Children.Add(new TextBlock { Text = Lang.L("sekai.choose"), FontSize = 12.5, FontWeight = FontWeights.SemiBold, Foreground = Toy.B("111111"), VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(new TextBlock { Text = "▾", FontSize = 12, FontWeight = FontWeights.Bold, Foreground = Toy.B("111111"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) });
        }
        else
        {
            row.Children.Add(new TextBlock { Text = "+", FontSize = 15, FontWeight = FontWeights.Bold, Foreground = Toy.B(Toy.Accent(model)), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, -1, 6, 0) });
            row.Children.Add(new TextBlock { Text = Lang.L("pack.import"), FontSize = 12.5, FontWeight = FontWeights.SemiBold, Foreground = Toy.B("111111"), VerticalAlignment = VerticalAlignment.Center });
        }

        b.Content = new Border
        {
            Height = 36,
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(pack != null ? 5 : 12, 0, 12, 0),
            Background = Toy.B(Toy.Card(model)),
            BorderBrush = Toy.B(Toy.Accent(model), 0.35),
            BorderThickness = new Thickness(1.5),
            Child = row
        };
        AutomationProperties.SetName(b, pack != null ? Lang.L("sekai.choose") : Lang.L("pack.import"));
    }
}

/// Modal overlay inside Studio for browsing and searching pack characters by group.
sealed class PackRosterOverlay : Grid
{
    readonly Window owner;
    readonly Model model;
    readonly Action onClose;
    readonly TextBox searchBox;
    readonly TextBlock countText;
    readonly Button clearBtn;
    readonly StackPanel listHost;
    readonly Border emptyBox;
    PackCharacter[] currentMatches = Array.Empty<PackCharacter>();

    public PackRosterOverlay(Window owner, Model model, Action onClose)
    {
        this.owner = owner; this.model = model; this.onClose = onClose;
        Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(72, 0, 0, 0));
        MouseLeftButtonDown += (o, e) => { if (ReferenceEquals(e.OriginalSource, this)) onClose(); };
        PreviewKeyDown += (o, e) => { if (e.Key == Key.Escape) { onClose(); e.Handled = true; } };

        var card = new Border
        {
            Width = 768,
            Height = 626,
            CornerRadius = new CornerRadius(22),
            Background = Toy.B(Toy.Card(model)),
            BorderBrush = Toy.B("000000", 0.14),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var root = new DockPanel();

        // Top bar
        var top = new DockPanel { Margin = new Thickness(18, 14, 18, 12) };
        var closeBtn = new Button
        {
            Style = Toy.Get("bare"),
            Content = new Border
            {
                Width = 30, Height = 30, CornerRadius = new CornerRadius(15), Background = Toy.B("000000", 0.07),
                Child = new TextBlock { Text = "✕", FontSize = 12, FontWeight = FontWeights.Bold, Foreground = Toy.B("111111"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
            },
            ToolTip = Lang.L("sekai.close")
        };
        closeBtn.Click += (o, e) => onClose();
        DockPanel.SetDock(closeBtn, Dock.Right); top.Children.Add(closeBtn);

        var manageBtn = new Button
        {
            Style = Toy.Get("bare"),
            Margin = new Thickness(8, 0, 8, 0),
            Content = new Border
            {
                Height = 30, CornerRadius = new CornerRadius(15), Padding = new Thickness(11, 0, 11, 0), Background = Toy.B("000000", 0.07),
                Child = new TextBlock { Text = Lang.L("pack.change"), FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Toy.B("111111"), VerticalAlignment = VerticalAlignment.Center }
            }
        };
        manageBtn.Click += (o, e) =>
        {
            var menu = PackActions.BuildMenu(owner, model, () => onClose());
            menu.PlacementTarget = manageBtn;
            menu.IsOpen = true;
        };
        DockPanel.SetDock(manageBtn, Dock.Right); top.Children.Add(manageBtn);

        // Search capsule
        searchBox = new TextBox
        {
            BorderThickness = new Thickness(0), Background = Brushes.Transparent, FontSize = 13,
            VerticalContentAlignment = VerticalAlignment.Center, Width = 175
        };
        var placeholder = new TextBlock
        {
            Text = Lang.L("sekai.search"), FontSize = 12.5, Foreground = Toy.B(Toy.Soft(model), 0.7),
            VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false, Margin = new Thickness(2, 0, 0, 0)
        };
        clearBtn = new Button
        {
            Style = Toy.Get("bare"), Visibility = Visibility.Collapsed, ToolTip = Lang.L("sekai.clear"),
            Content = new TextBlock { Text = "✕", FontSize = 11, FontWeight = FontWeights.Bold, Foreground = Toy.B(Toy.Soft(model)), Margin = new Thickness(4, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center }
        };
        clearBtn.Click += (o, e) => { searchBox.Text = ""; searchBox.Focus(); };
        searchBox.TextChanged += (o, e) =>
        {
            bool empty = string.IsNullOrEmpty(searchBox.Text);
            placeholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            clearBtn.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            Rebuild();
        };
        searchBox.KeyDown += (o, e) => { if (e.Key == Key.Enter && currentMatches.Length == 1) { Select(currentMatches[0]); e.Handled = true; } };

        var searchWrap = new Grid();
        searchWrap.Children.Add(placeholder);
        searchWrap.Children.Add(searchBox);
        var searchRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        searchRow.Children.Add(searchWrap);
        searchRow.Children.Add(clearBtn);
        var searchPill = new Border
        {
            Height = 32, CornerRadius = new CornerRadius(16), Padding = new Thickness(12, 0, 10, 0),
            Background = Brushes.White, BorderBrush = Toy.B(Toy.Accent(model), 0.35), BorderThickness = new Thickness(1),
            Child = searchRow
        };
        DockPanel.SetDock(searchPill, Dock.Right); top.Children.Add(searchPill);

        var leftTitle = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        leftTitle.Children.Add(new TextBlock { Text = Lang.L("sekai.choose"), FontSize = 18, FontWeight = FontWeights.Bold, Foreground = Toy.B("111111") });
        countText = new TextBlock { FontSize = 12, FontWeight = FontWeights.Bold, Foreground = Toy.B(Toy.Ink(model)), VerticalAlignment = VerticalAlignment.Center };
        leftTitle.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(10), Height = 21, Padding = new Thickness(8, 0, 8, 0),
            Background = Toy.B(Toy.Accent(model)), Margin = new Thickness(9, 0, 0, 0), Child = countText
        });
        top.Children.Add(leftTitle);

        DockPanel.SetDock(top, Dock.Top); root.Children.Add(top);
        var sep = new Border { Height = 1, Background = Toy.B("000000", 0.1), Margin = new Thickness(18, 0, 18, 0) };
        DockPanel.SetDock(sep, Dock.Top); root.Children.Add(sep);

        listHost = new StackPanel { Margin = new Thickness(18, 12, 18, 16) };
        var scroller = new ScrollViewer { Content = listHost, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        emptyBox = new Border
        {
            Visibility = Visibility.Collapsed,
            Child = new TextBlock { Text = Lang.L("sekai.empty"), FontSize = 14, Foreground = Toy.B(Toy.Soft(model)), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
        };
        var bodyGrid = new Grid();
        bodyGrid.Children.Add(scroller);
        bodyGrid.Children.Add(emptyBox);
        root.Children.Add(bodyGrid);

        card.Child = root;
        Children.Add(card);
        Rebuild();
        Loaded += (o, e) => searchBox.Focus();
    }

    void Select(PackCharacter c)
    {
        model.SelectCharacter(c.Id);
        onClose();
    }

    void Rebuild()
    {
        listHost.Children.Clear();
        var pack = model.Pack;
        if (pack == null) { countText.Text = "0"; emptyBox.Visibility = Visibility.Visible; return; }

        var terms = (searchBox.Text ?? "").Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        IEnumerable<PackCharacter> filtered = pack.Characters;
        if (terms.Length > 0)
        {
            filtered = filtered.Where(c =>
            {
                var labels = new List<string> { c.Chinese, c.Japanese, c.English, c.Group };
                if (c.UnitSearchNames != null) labels.AddRange(c.UnitSearchNames);
                return terms.All(term => term == c.Id.ToString() || labels.Any(l => l != null && l.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0));
            });
        }
        currentMatches = filtered.ToArray();
        countText.Text = currentMatches.Length.ToString();
        emptyBox.Visibility = currentMatches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

        // Preserve manifest group order
        var groups = new List<(string name, List<PackCharacter> members)>();
        foreach (var c in currentMatches)
        {
            int idx = groups.FindIndex(g => g.name == c.Group);
            if (idx >= 0) groups[idx].members.Add(c);
            else groups.Add((c.Group, new List<PackCharacter> { c }));
        }

        int activeId = model.Current.IsPack ? model.Current.CharacterId : 0;
        foreach (var grp in groups)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            var gLabel = new TextBlock
            {
                Text = grp.name.Replace("×", "×\n"), Width = 122, FontSize = 12.5, FontWeight = FontWeights.Bold,
                Foreground = Toy.B(Toy.Soft(model)), TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 14, 10, 0)
            };
            DockPanel.SetDock(gLabel, Dock.Left); row.Children.Add(gLabel);

            var grid = new UniformGrid { Columns = 4, Margin = new Thickness(0, 0, -6, 0) };
            foreach (var c in grp.members) grid.Children.Add(MakeTile(c, c.Id == activeId));
            row.Children.Add(grid);
            listHost.Children.Add(row);
        }
    }

    UIElement MakeTile(PackCharacter c, bool selected)
    {
        var avatar = new Grid { Width = 44, Height = 44, Margin = new Thickness(0, 0, 6, 0) };
        avatar.Children.Add(new Border
        {
            Width = 44, Height = 44, CornerRadius = new CornerRadius(22), Background = Toy.B(c.Color, 0.2), ClipToBounds = true,
            Child = new Image { Source = PackImages.Portrait(c), Width = 42, Height = 42, Stretch = Stretch.Uniform }
        });
        if (selected)
        {
            avatar.Children.Add(new Border
            {
                Width = 16, Height = 16, CornerRadius = new CornerRadius(8), Background = Toy.B(Toy.Accent(model)),
                BorderBrush = Brushes.White, BorderThickness = new Thickness(1.5),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
                Child = new TextBlock { Text = "✓", FontSize = 9.5, FontWeight = FontWeights.Bold, Foreground = Toy.B(Toy.Ink(model)), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
            });
        }

        var parts = c.Name.Split(new[] { " · " }, StringSplitOptions.None);
        var textCol = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        textCol.Children.Add(new TextBlock
        {
            Text = parts[0], FontSize = 12, FontWeight = selected ? FontWeights.Bold : FontWeights.SemiBold,
            Foreground = Toy.B("111111"), TextWrapping = TextWrapping.Wrap, MaxHeight = 32
        });
        if (parts.Length > 1)
            textCol.Children.Add(new TextBlock { Text = parts[1], FontSize = 10.5, FontWeight = FontWeights.Bold, Foreground = Toy.B(Toy.Soft(model)) });

        var content = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(avatar, Dock.Left); content.Children.Add(avatar); content.Children.Add(textCol);

        var border = new Border
        {
            Height = 52, CornerRadius = new CornerRadius(12), Padding = new Thickness(6, 3, 6, 3),
            Background = Toy.B(Toy.Tile(model)),
            BorderBrush = selected ? Toy.B(Toy.Accent(model)) : Brushes.Transparent,
            BorderThickness = new Thickness(2),
            Child = content
        };
        var btn = new Button { Style = Toy.Get("bare"), Content = border, Margin = new Thickness(0, 0, 6, 6), ToolTip = c.Name + " · " + c.Group };
        btn.MouseEnter += (o, e) => { if (!selected) border.BorderBrush = Toy.B(Toy.Accent(model), 0.5); };
        btn.MouseLeave += (o, e) => { if (!selected) border.BorderBrush = Brushes.Transparent; };
        btn.Click += (o, e) => Select(c);
        AutomationProperties.SetName(btn, c.Name);
        return btn;
    }
}

/// Builds expression tiles and solo/duet voice controls inside Studio's right-hand panel for pack characters.
static class PackPanel
{
    public static void AddExpressionTiles(StackPanel side, Model model, List<Action<Skin>> updates)
    {
        var label = Toy.Name(Lang.L("pack.expression")); label.Margin = new Thickness(0, 0, 0, 4); side.Children.Add(label);
        var grid = new UniformGrid { Columns = 3, Margin = new Thickness(0, 0, -6, 10) };
        var items = new List<(PackExpression expr, Border box, TextBlock txt, Image img)>();

        foreach (PackExpression e in Enum.GetValues(typeof(PackExpression)))
        {
            var captured = e;
            var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
            Image img = null;
            if (e == PackExpression.auto)
            {
                stack.Children.Add(new TextBlock
                {
                    Text = "✦", FontSize = 24, Height = 46, TextAlignment = TextAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center, Padding = new Thickness(0, 6, 0, 0)
                });
            }
            else
            {
                img = new Image { Width = 46, Height = 46, Stretch = Stretch.Uniform };
                stack.Children.Add(img);
            }
            var txt = new TextBlock { Text = Lang.L("pack." + e), FontSize = 10.5, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap };
            stack.Children.Add(txt);
            var box = new Border { CornerRadius = new CornerRadius(10), Padding = new Thickness(4, 5, 4, 6), Child = stack };
            var btn = new Button { Style = Toy.Get("bare"), Content = box, Margin = new Thickness(0, 0, 6, 6) };
            btn.Click += (o, ev) => model.Edit(st => st.expression = captured == PackExpression.auto ? null : captured.ToString());
            AutomationProperties.SetName(btn, Lang.L("pack.expression") + ": " + Lang.L("pack." + e));
            grid.Children.Add(btn);
            items.Add((e, box, txt, img));
        }

        updates.Add(s =>
        {
            var cur = s.PackExpr;
            foreach (var it in items)
            {
                bool on = cur == it.expr;
                it.box.Background = Toy.B(on ? Toy.Accent(model) : Toy.Tile(model));
                it.txt.Foreground = Toy.B(on ? Toy.Ink(model) : "111111");
                it.txt.FontWeight = on ? FontWeights.Bold : FontWeights.Normal;
                if (it.img != null) it.img.Source = PackImages.ExpressionHead(s, it.expr, model.Pack);
                else if (it.box.Child is StackPanel sp && sp.Children[0] is TextBlock star)
                    star.Foreground = Toy.B(on ? Toy.Ink(model) : Toy.Accent(model));
            }
        });
        side.Children.Add(grid);
    }

    public static void AddVoiceControls(StackPanel side, Model model, int number, Action audition, Func<bool> isFilling)
    {
        var pack = model.Pack;
        if (pack == null || !pack.ById.ContainsKey(number)) return;
        var mode = model.VoiceMode(number);
        var partners = pack.Partners(number);
        bool paired = partners.Count > 0 && mode.Kind == PackVoiceKind.Duet;

        void SelectMode(PackVoiceMode next)
        {
            if (isFilling() || model.Current.CharacterId != number) return;
            model.ChooseVoice(next, number);
            audition();
        }

        // Top row: label + Solo/Duet toggle + Preview speaker button
        var top = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var previewBtn = new Button
        {
            Style = Toy.Get("bare"),
            ToolTip = Lang.L(model.VoiceEnabled ? "sekai.preview" : "sekai.unmute"),
            Content = new Border
            {
                Width = 30, Height = 30, CornerRadius = new CornerRadius(15), Background = Toy.B(Toy.Accent(model)),
                Child = new TextBlock
                {
                    Text = model.VoiceEnabled ? "🔊" : "🔇", FontSize = 13,
                    Foreground = Toy.B(Toy.Ink(model)), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                }
            }
        };
        previewBtn.Click += (o, e) => { if (!model.VoiceEnabled) model.VoiceEnabled = true; audition(); };
        DockPanel.SetDock(previewBtn, Dock.Right); top.Children.Add(previewBtn);

        if (partners.Count > 0)
        {
            var seg = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(2) };
            Button SegBtn(string text, bool active, Action onClick)
            {
                var b = new Button
                {
                    Style = Toy.Get("bare"),
                    Content = new Border
                    {
                        Height = 24, CornerRadius = new CornerRadius(12), Padding = new Thickness(9, 0, 9, 0),
                        Background = active ? Toy.B(Toy.Accent(model)) : Brushes.Transparent,
                        Child = new TextBlock { Text = text, FontSize = 11.5, FontWeight = active ? FontWeights.Bold : FontWeights.SemiBold, Foreground = Toy.B(active ? Toy.Ink(model) : "111111"), VerticalAlignment = VerticalAlignment.Center }
                    }
                };
                b.Click += (o, e) => onClick();
                return b;
            }
            seg.Children.Add(SegBtn(Lang.L("sekai.solo"), !paired, () => SelectMode(model.SoloMode(number))));
            seg.Children.Add(SegBtn(Lang.L("sekai.duet"), paired, () =>
            {
                var pref = pack.ById[number].PreferredPartner;
                var first = partners.FirstOrDefault(p => p.Id == pref) ?? partners[0];
                SelectMode(model.LastDuet(number) ?? PackVoiceMode.Duet(first.Id, null));
            }));
            var pill = new Border { CornerRadius = new CornerRadius(14), Background = Toy.B("000000", 0.08), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 8, 0), Child = seg };
            DockPanel.SetDock(pill, Dock.Right); top.Children.Add(pill);
        }

        var title = Toy.Name(Lang.L("pack.voice")); title.VerticalAlignment = VerticalAlignment.Center;
        top.Children.Add(title);
        side.Children.Add(top);

        if (paired)
        {
            int other = mode.Partner;
            var partnerChar = pack.ById[other];
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
            var avatar = new Border
            {
                Width = 30, Height = 30, CornerRadius = new CornerRadius(15), Background = Brushes.White, ClipToBounds = true, Margin = new Thickness(0, 0, 6, 0),
                Child = new Image { Source = PackImages.Portrait(partnerChar), Width = 28, Height = 28, Stretch = Stretch.Uniform }
            };
            DockPanel.SetDock(avatar, Dock.Left); row.Children.Add(avatar);

            var grid = new UniformGrid { Columns = 2 };
            var pBox = new ComboBox { Height = 30, Margin = new Thickness(0, 0, 6, 0) };
            foreach (var p in partners) pBox.Items.Add(new ComboItem(p.Name, p.Id));
            pBox.SelectedIndex = Math.Max(0, partners.FindIndex(p => p.Id == other));
            pBox.SelectionChanged += (o, e) => { if (pBox.SelectedItem is ComboItem ci) SelectMode(PackVoiceMode.Duet((int)ci.Value, null)); };

            var lines = pack.Dialogue(number, other);
            var lBox = new ComboBox { Height = 30 };
            lBox.Items.Add(new ComboItem(Lang.L("sekai.randomLine"), null));
            foreach (var ln in lines) lBox.Items.Add(new ComboItem(ln.Label, ln.Key));
            int selIdx = string.IsNullOrEmpty(mode.DuetKey) ? 0 : lines.ToList().FindIndex(l => l.Key == mode.DuetKey) + 1;
            lBox.SelectedIndex = Math.Max(0, selIdx);
            lBox.SelectionChanged += (o, e) => { if (lBox.SelectedItem is ComboItem ci) SelectMode(PackVoiceMode.Duet(other, ci.Value as string)); };

            grid.Children.Add(pBox); grid.Children.Add(lBox);
            row.Children.Add(grid);
            side.Children.Add(row);
        }
        else
        {
            var solos = pack.Solos(number);
            var soloMode = model.SoloMode(number);
            var box = new ComboBox { Height = 30, Margin = new Thickness(0, 0, 0, 12) };
            box.Items.Add(new ComboItem(Lang.L("pack.clipRandom"), PackVoiceMode.Random));
            foreach (var ln in solos) box.Items.Add(new ComboItem(ln.Label, PackVoiceMode.Fixed(ln)));
            int sel = soloMode.Kind == PackVoiceKind.Random ? 0 : solos.ToList().FindIndex(v => Equals(v, soloMode.FixedLine)) + 1;
            box.SelectedIndex = Math.Max(0, sel);
            box.SelectionChanged += (o, e) => { if (box.SelectedItem is ComboItem ci) SelectMode((PackVoiceMode)ci.Value); };
            side.Children.Add(box);
        }
    }

    sealed class ComboItem
    {
        public readonly string Text;
        public readonly object Value;
        public ComboItem(string t, object v) { Text = t; Value = v; }
        public override string ToString() => Text;
    }
}
