using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace UVAO;

internal sealed record Settings(string Theme = "Тёмная", string City = "Москва", bool Motion = true);

internal sealed class App : Application
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Contains("--gallery")) {
            var gallery = new App();
            using var preview = new Desktop(gallery, preview: true);
            preview.SaveGallery();
            return;
        }
        if (args.Contains("--check")) { SmokeCheck(); return; }
        using var instance = new Mutex(true, @"Local\UVAO.Desktop.V4", out bool first);
        if (!first) return;
        var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var desktop = new Desktop(app);
        app.Exit += (_, _) => desktop.Dispose();
        desktop.Show();
        app.Run();
    }

    private static void SmokeCheck()
    {
        string? windowError = null;
        try
        {
            var application = new App();
            using var desktop = new Desktop(application, preview: true);
            var loop = new DispatcherFrame();
            var previews = desktop.SavePreviews();
            previews.GetAwaiter().OnCompleted(() => loop.Continue = false);
            Dispatcher.PushFrame(loop);
            previews.GetAwaiter().GetResult();
        }
        catch (Exception ex) { windowError = ex.ToString(); }
        var monitor = new SystemMonitor();
        monitor.Read();
        Thread.Sleep(150);
        var system = monitor.Read();
        var network = monitor.Network();
        using var media = new MediaBridge();
        var (reply, weather) = Task.Run(async () =>
        {
            var mediaTask = media.Send("list");
            string temperature;
            try { temperature = (await Weather.Read("Москва")).Temperature; }
            catch (Exception ex) { temperature = ex.GetType().Name; }
            return (await mediaTask, temperature);
        }).GetAwaiter().GetResult();
        string volume;
        try { volume = Audio.Read().ToString("P0"); }
        catch (Exception ex) { volume = ex.GetType().Name; }
        File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "smoke-check.json"),
            JsonSerializer.Serialize(new { WindowError = windowError, system.Cpu, system.Total, system.DiskTotal, network.Name, volume,
                MediaCount = reply.Items?.Length, MediaError = reply.Error, weather }));
    }
}

internal sealed class Desktop : IDisposable
{
    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UVAO", "settings.json");
    private static readonly string[] Themes = ["Светлая", "Тёмная", "Юля"];
    private readonly Application app;
    private readonly Window launcher, panel;
    private readonly Border frame;
    private readonly Forms.NotifyIcon tray;
    private readonly Fog fog, emblem;
    private readonly Image cover = new() { Stretch = Stretch.UniformToFill, ClipToBounds = true };
    private readonly TextBlock trackTitle = Label("",16,true);
    private string? coverKey;
    private DateTime nextCoverRead;
    private int coverRequest;
    private Task coverTask = Task.CompletedTask;
    private async Task LoadCover(Session? session)
    {
        string? key = session?.Thumbnail is null ? null : session.Source + "|" + session.Title + "|" + session.Artist;
        if (coverKey == key && (key == null || DateTime.UtcNow < nextCoverRead)) return;
        nextCoverRead = DateTime.UtcNow.AddSeconds(12);
        int request = ++coverRequest;
        if (coverKey != key) cover.Source = null;
        coverKey = key;
        if (key == null) return;
        try {
            using var stream = await session!.Thumbnail!.OpenReadAsync();
            using var input = stream.AsStreamForRead();
            var img = new BitmapImage();
            img.BeginInit(); img.CacheOption = BitmapCacheOption.OnLoad;
            img.DecodePixelWidth = 192; img.StreamSource = input; img.EndInit(); img.Freeze();
            if (request == coverRequest) cover.Source = img;
        } catch (Exception) { /* Artwork is optional. */ }
    }
    private readonly MediaBridge media = new();
    private readonly SystemMonitor monitor = new();
    private readonly DispatcherTimer timer;
    private readonly Grid layout = new();
    private readonly StackPanel pages = new();
    private readonly StackPanel dashboard = new(), chat = new(), preferences = new();
    private readonly TextBlock clock, cpu, ram, disk, network, traffic, weather, forecast, mediaInfo;
    private readonly TextBlock cpuDetail, ramDetail, diskDetail;
    private readonly ProgressBar cpuBar, ramBar, diskBar;
    private readonly ComboBox sources, themes;
    private readonly ComboBox category;
    private readonly Dictionary<(string Source, string Title), string> categories = new();
    private readonly Button previous, toggle, next;
    private readonly Slider position, volume;
    private readonly TextBox city, input;
    private readonly ListBox messages = new() { Height = 248 };
    private readonly TextBlock settingsStatus;
    private Settings settings;
    private Session[] sessions = [];
    private Session? selected;
    private string filter = "Все";
    private bool syncing, busy;
    private DateTimeOffset nextWeather;
    private int weatherRequest;

    public Desktop(Application app, bool preview = false)
    {
        this.app = app;
        app.Resources.MergedDictionaries.Add((ResourceDictionary)Application.LoadComponent(
            new Uri("/UVAO;component/Theme.xaml", UriKind.Relative)));
        settings = Load();
        launcher = Shell("UVAO — значок", 66);
        launcher.Height = 66;
        launcher.ShowActivated = false;
        fog = new Fog(TogglePanel);
        launcher.Content = fog;

        panel = Shell("UVAO — рабочий стол", 492);
        panel.SizeToContent = SizeToContent.Height;
        panel.MaxHeight = SystemParameters.WorkArea.Height - 92;
        panel.Width = Math.Min(492, SystemParameters.WorkArea.Width - 24);
        panel.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) HidePanel(); };
        panel.Closing += (_, e) => { e.Cancel = true; HidePanel(); };
        frame = new Border { CornerRadius = new CornerRadius(19), BorderThickness = new Thickness(1),
            Padding = new Thickness(12), Child = layout };
        BindBrush(frame, Border.BackgroundProperty, "Base");
        BindBrush(frame, Border.BorderBrushProperty, "Line");
        panel.Content = frame;
        launcher.LocationChanged += (_,_) => { if (panel.IsVisible) Anchor(); };
        panel.SizeChanged += (_,_) => { if (panel.IsVisible) Anchor(); };
        Point dragStart = default;
        fog.PreviewMouseLeftButtonDown += (_,e) => dragStart = e.GetPosition(fog);
        fog.PreviewMouseMove += (_,e) => {
            if (!fog.IsMouseCaptured || e.LeftButton != MouseButtonState.Pressed) return;
            var delta = e.GetPosition(fog) - dragStart;
            if (Math.Abs(delta.X)<SystemParameters.MinimumHorizontalDragDistance && Math.Abs(delta.Y)<SystemParameters.MinimumVerticalDragDistance) return;
            fog.ReleaseMouseCapture(); launcher.DragMove();
        };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var chrome = new StackPanel();
        layout.Children.Add(chrome);
        var heading = new DockPanel { Margin = new Thickness(0, 0, 0, 13) };
        chrome.Children.Add(heading);
        var close = Button("−", (_, _) => HidePanel());
        close.ToolTip = "Скрыть"; close.Width = close.Height = 30;
        DockPanel.SetDock(close, Dock.Right);
        heading.Children.Add(close);
        

        var tabs = Row();
        DockPanel.SetDock(tabs,Dock.Right); heading.Children.Add(tabs); heading.Children.Add(Label("UVAO",22,true));
        
        AddTabs(tabs, ["Обзор", "Команды", "Настройки"], "Обзор", name =>
        {
            dashboard.Visibility = ShowWhen(name == "Обзор");
            chat.Visibility = ShowWhen(name == "Команды");
            preferences.Visibility = ShowWhen(name == "Настройки");
            if (name == "Команды") input?.Focus();
        });
        var scroller = new ScrollViewer { Content = pages, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false };
        Grid.SetRow(scroller, 1);
        layout.Children.Add(scroller);
        foreach (var page in new[] { dashboard, chat, preferences }) pages.Children.Add(page);
        chat.Visibility = preferences.Visibility = Visibility.Collapsed;

        var hero = new DockPanel();
        emblem = new Fog(null) { Width = 37, Height = 37, Margin = new Thickness(0, 0, 13, 0) };
        DockPanel.SetDock(emblem, Dock.Left);
        hero.Children.Add(emblem);
        var greeting = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        hero.Children.Add(greeting);
        greeting.Children.Add(Label("Ассистент на рабочем столе", 16, true));
        clock = Label("", 12, subtle: true);
        greeting.Children.Add(clock);
        var heroCard = Card(hero);
        BindBrush(heroCard, Border.BackgroundProperty, "Wash");
        

        dashboard.Children.Add(heroCard);
        var pair = new Grid();
        pair.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.05,GridUnitType.Star) });
        pair.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        pair.ColumnDefinitions.Add(new ColumnDefinition());
        dashboard.Children.Add(pair);
        var player = new StackPanel();
        var playerHead = new DockPanel();
        var filters = Row();
        DockPanel.SetDock(filters, Dock.Right);
        
        AddTabs(filters, ["Все", "Музыка", "Видео"], filter, name => { filter = name; RenderMedia(); });
        playerHead.Children.Add(Label("Плеер", 15, true));
        player.Children.Add(playerHead);
        sources = new ComboBox { Margin = new Thickness(0, 8, 0, 3), MinHeight = 28, DisplayMemberPath = "Label" };
        AutomationProperties.SetName(sources, "Источник воспроизведения");
        sources.SelectionChanged += (_, _) =>
        {
            if (!syncing && sources.SelectedItem is MediaOption option) { selected = option.Session; UpdateControls(); }
        };
        
        mediaInfo = Label("Поиск медиасессий…", 12, subtle: true);
        var now = new DockPanel { Margin = new Thickness(0,6,0,3) };
        var sleeve = new Grid { Width = 60, Height = 60 };
        var note = Label("♫",24,true);
        note.HorizontalAlignment = HorizontalAlignment.Center;
        sleeve.Children.Add(note);
        sleeve.Children.Add(cover);
        var backing = new Border { Child = sleeve, CornerRadius = new CornerRadius(8), Margin = new Thickness(0,0,9,0) };
        BindBrush(backing, Border.BackgroundProperty, "Wash");
        now.Children.Add(backing);
        var details = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        details.Children.Add(trackTitle); details.Children.Add(mediaInfo);
        mediaInfo.TextWrapping = TextWrapping.Wrap; mediaInfo.MaxHeight = 38;
        now.Children.Add(details);
        player.Children.Add(now);
        var sourceMenu = new ContextMenu();
        now.ContextMenu = sourceMenu;
        var choose = Button("⋯", (_, _) => { sourceMenu.PlacementTarget = now; sourceMenu.IsOpen = true; });
        choose.ToolTip = "Источник и категория";
        DockPanel.SetDock(choose, Dock.Right);
        DockPanel.SetDock(choose,Dock.Right);
        playerHead.Children.Insert(0,choose);
        sourceMenu.Opened += (_, _) =>
        {
            sourceMenu.Items.Clear();
            foreach (var name in new[] { "Все", "Музыка", "Видео" }) {
                var tab = new MenuItem { Header = name, IsChecked = filter == name };
                tab.Click += (_,_) => { filter = name; RenderMedia(); }; sourceMenu.Items.Add(tab);
            }
            sourceMenu.Items.Add(new Separator());
            foreach (var item in sessions)
            {
                var entry = new MenuItem { Header = SourceName(item.Source) + " · " + item.Title, IsChecked = selected?.Id == item.Id };
                entry.Click += (_, _) => { selected = item; UpdateControls(); };
                sourceMenu.Items.Add(entry);
            }
            if (selected is not Session current) return;
            sourceMenu.Items.Add(new Separator());
            foreach (string kind in new[] { "Авто", "Музыка", "Видео" })
            {
                var entry = new MenuItem { Header = kind };
                entry.Click += (_, _) => {
                    if (kind == "Авто") categories.Remove((current.Source,current.Title));
                    else categories[(current.Source,current.Title)] = kind;
                    RenderMedia();
                };
                sourceMenu.Items.Add(entry);
            }
        };
        category = new ComboBox { ItemsSource = new[] { "Авто", "Музыка", "Видео" },
            MinHeight = 24, Margin = new Thickness(0, 4, 0, 0), HorizontalAlignment = HorizontalAlignment.Right };
        category.ToolTip = "Категория текущей медиасессии";
        AutomationProperties.SetName(category, "Категория текущей медиасессии");
        category.SelectionChanged += (_, _) =>
        {
            if (syncing || selected is not Session session || category.SelectedItem is not string value) return;
            var key = (session.Source, session.Title);
            if (value == "Авто") categories.Remove(key);
            else categories[key] = value;
            RenderMedia();
        };
        
        position = new Slider { Margin = new Thickness(0, 4, 0, 2), Minimum = 0, Maximum = 1 };
        AutomationProperties.SetName(position, "Позиция воспроизведения");
        position.AddHandler(ThumbDragCompleted, new System.Windows.Controls.Primitives.DragCompletedEventHandler(
            async (_, _) => await MediaAction("seek", position.Value)));
        position.PreviewKeyUp += async (_, e) =>
        {
            if (e.Key is Key.Left or Key.Right or Key.Home or Key.End or Key.Up or Key.Down)
                await MediaAction("seek", position.Value);
        };
        player.Children.Add(position);
        var playback = Row();
        playback.HorizontalAlignment = HorizontalAlignment.Center;
        previous = Button("❮", async (_, _) => await MediaAction("previous"));
        toggle = Button("Играть", async (_, _) => await MediaAction("toggle"));
        next = Button("❯", async (_, _) => await MediaAction("next"));
        foreach (var button in new[] { previous, toggle, next }) playback.Children.Add(button);
        toggle.Width = toggle.Height = 36;
        BindBrush(toggle, Control.BackgroundProperty, "Accent"); BindBrush(toggle,Control.ForegroundProperty,"Base");
        previous.ToolTip = "Предыдущий"; next.ToolTip = "Следующий"; toggle.ToolTip = "Воспроизведение / пауза"; player.Children.Add(playback);
        var audioRow = new DockPanel { Margin = new Thickness(0, 7, 0, 0) };
        audioRow.Children.Add(Label("Громкость плеера", 12, subtle: true));
        volume = new Slider { Minimum = 0, Maximum = 100, Margin = new Thickness(10, 0, 0, 0) };
        AutomationProperties.SetName(volume, "Громкость приложения");
        volume.ValueChanged += (_, _) =>
        {
            if (!syncing) TrySetVolume(volume.Value);
        };
        audioRow.Children.Add(volume);
        
        pair.Children.Add(Card(player));

        var system = new StackPanel();
        system.Children.Add(Label("Система", 16, true));
        var metrics = new Grid { Margin = new Thickness(0, 9, 0, 0) };
        for (int i = 0; i < 3; i++) metrics.ColumnDefinitions.Add(new ColumnDefinition());
        (cpu, cpuBar, cpuDetail) = Metric(metrics, 0, "ЦП");
        (ram, ramBar, ramDetail) = Metric(metrics, 1, "ОЗУ");
        (disk, diskBar, diskDetail) = Metric(metrics, 2, "Диск");
        system.Children.Add(metrics);
        var systemCard = Card(system); Grid.SetColumn(systemCard,2); pair.Children.Add(systemCard);
        dashboard.Children.Add(Card(audioRow));

        var bottom = new Grid();
        bottom.ColumnDefinitions.Add(new ColumnDefinition());
        bottom.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        bottom.ColumnDefinitions.Add(new ColumnDefinition());
        (network, traffic) = Tile(bottom, 0, "Сеть");
        (weather, forecast) = Tile(bottom, 2, "Погода");
        dashboard.Children.Add(bottom);

        chat.Children.Add(Label("Локальные команды", 18, true));
        chat.Children.Add(Label("Например: система, погода, пауза, громкость 40", 12, subtle: true));
        messages.Margin = new Thickness(0, 8, 0, 8);
        BindBrush(messages, Control.BackgroundProperty, "Surface");
        BindBrush(messages, Control.ForegroundProperty, "Text");
        BindBrush(messages, Control.BorderBrushProperty, "Line");
        chat.Children.Add(messages);
        var commandBar = new DockPanel();
        var send = Button("Отправить", async (_, _) => await RunCommand());
        DockPanel.SetDock(send, Dock.Right);
        commandBar.Children.Add(send);
        input = Entry("Команда");
        input.MaxLength = 200;
        input.KeyDown += async (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; await RunCommand(); } };
        commandBar.Children.Add(input);
        chat.Children.Add(commandBar);

        preferences.Children.Add(Label("UVAO · 0.4 бета", 18, true));
        preferences.Children.Add(Label("Оформление", 14, true));
        themes = new ComboBox { ItemsSource = Themes, SelectedItem = settings.Theme,
            MinHeight = 30, Margin = new Thickness(0, 6, 0, 9) };
        AutomationProperties.SetName(themes, "Тема");
        themes.SelectionChanged += (_, _) =>
        {
            if (themes.SelectedItem is string name) { settings = settings with { Theme = name }; ApplyTheme(); Save(); }
        };
        preferences.Children.Add(themes);
        var motion = new CheckBox { Content = "Анимация тумана", IsChecked = settings.Motion,
            Margin = new Thickness(0, 0, 0, 16) };
        BindBrush(motion, Control.ForegroundProperty, "Text");
        motion.Click += (_, _) => { settings = settings with { Motion = motion.IsChecked == true }; ApplyTheme(); Save(); };
        preferences.Children.Add(motion);
        preferences.Children.Add(Label("Город для погоды", 16, true));
        preferences.Children.Add(Label("Название города отправляется в Open-Meteo.", 12, subtle: true));
        var cityRow = new DockPanel { Margin = new Thickness(0, 6, 0, 8) };
        var apply = Button("Сохранить", async (_, _) => await ChangeCity());
        DockPanel.SetDock(apply, Dock.Right);
        cityRow.Children.Add(apply);
        city = Entry("Город");
        city.Text = settings.City;
        city.MaxLength = 65;
        city.KeyDown += async (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; await ChangeCity(); } };
        cityRow.Children.Add(city);
        preferences.Children.Add(cityRow);
        settingsStatus = Label("", 12, subtle: true);
        preferences.Children.Add(settingsStatus);
        preferences.Children.Add(Button("Выйти из UVAO", (_, _) => app.Shutdown()));

        tray = new Forms.NotifyIcon { Icon = System.Drawing.SystemIcons.Application, Text = "UVAO", Visible = !preview };
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Открыть UVAO", null, (_, _) => app.Dispatcher.Invoke(OpenPanel));
        menu.Items.Add("Выйти", null, (_, _) => app.Dispatcher.Invoke(app.Shutdown));
        tray.ContextMenuStrip = menu;
        tray.DoubleClick += (_, _) => OpenPanel();
        timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += async (_, _) => await Refresh();
        ApplyTheme();
        RenderMedia();
    }

    private static readonly RoutedEvent ThumbDragCompleted = System.Windows.Controls.Primitives.Thumb.DragCompletedEvent;
    private static Visibility ShowWhen(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;
    private static Window Shell(string title, double width) => new()
    {
        Title = title, Width = width, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
        AllowsTransparency = true, Background = Brushes.Transparent, ShowInTaskbar = false, Topmost = true
    };

    public void Show()
    {
        launcher.Show();
        launcher.Left = SystemParameters.WorkArea.Right - launcher.Width - 18;
        launcher.Top = SystemParameters.WorkArea.Bottom - launcher.Height - 17;
        OpenPanel();
    }

    private bool closing;
    private void HidePanel()
    {
        if (closing) return;
        if (!settings.Motion || !SystemParameters.ClientAreaAnimation) { panel.Hide(); return; }
        closing = true;
        var fade = new DoubleAnimation(panel.Opacity,0,TimeSpan.FromMilliseconds(160));
        fade.Completed += (_,_) => { panel.Hide(); panel.BeginAnimation(Window.OpacityProperty,null); closing = false; };
        panel.BeginAnimation(Window.OpacityProperty,fade);
    }
    private void Anchor()
    {
        var area = SystemParameters.WorkArea;
        panel.Left = Math.Clamp(launcher.Left + launcher.Width - panel.Width,area.Left,Math.Max(area.Left,area.Right-panel.Width));
        panel.Top = Math.Clamp(launcher.Top >= area.Top + panel.ActualHeight + 6 ? launcher.Top-panel.ActualHeight-6 : launcher.Top+launcher.Height+6,area.Top,Math.Max(area.Top,area.Bottom-panel.ActualHeight));
    }
    private void TogglePanel() { if (panel.IsVisible) HidePanel(); else OpenPanel(); }

    private void OpenPanel()
    {
        if (panel.IsVisible) { panel.Activate(); return; }
        panel.Left = SystemParameters.WorkArea.Right - panel.Width - 18;
        panel.Top = SystemParameters.WorkArea.Top + 8;
        panel.Show();
        panel.UpdateLayout();
        Anchor();
        panel.Activate();
        if (settings.Motion && SystemParameters.ClientAreaAnimation)
            panel.BeginAnimation(Window.OpacityProperty, new DoubleAnimation(0,1,TimeSpan.FromMilliseconds(210)) { FillBehavior = FillBehavior.Stop });
        timer.Start();
        _ = Refresh();
    }

    internal async Task SavePreviews()
    {
        panel.Content = null;
        var playback = await media.Send("list");
        sessions = playback.Items ?? [];
        RenderMedia(playback.Error);
        await coverTask;
        clock.Text = DateTime.Now.ToString("dddd, d MMMM  ·  HH:mm", System.Globalization.CultureInfo.GetCultureInfo("ru-RU"));
        var stats = monitor.Read();
        SetMetric(ram, ramBar, Percent(stats.Used, stats.Total));
        ramDetail.Text = Capacity(stats.Used, stats.Total);
        SetMetric(disk, diskBar, Percent(stats.DiskUsed, stats.DiskTotal));
        diskDetail.Text = $"{stats.Disk} {Capacity(stats.DiskUsed, stats.DiskTotal)}";
        try { (network.Text, traffic.Text) = monitor.Network(); }
        catch (System.Net.NetworkInformation.NetworkInformationException) { network.Text = "Сеть недоступна"; }
        forecast.Text = settings.City;
        RenderThemes();
    }

    internal void SaveGallery()
    {
        panel.Content = null;
        clock.Text = "Понедельник, 7 сентября · 18:42";
        trackTitle.Text = "Вечерний эфир";
        mediaInfo.Text = "Студия UVAO · 1:24 / 3:18";
        position.Maximum = 198; position.Value = 84;
        toggle.Content = "Ⅱ";
        foreach (var control in new Control[] { previous, toggle, next, position, volume }) control.IsEnabled = true;
        syncing = true; volume.Value = 36; syncing = false;
        SetMetric(cpu,cpuBar,18); cpuDetail.Text = "8 логич. ядер";
        SetMetric(ram,ramBar,42); ramDetail.Text = "6,7 / 16 ГиБ";
        SetMetric(disk,diskBar,58); diskDetail.Text = "C: 290 / 500 ГиБ";
        network.Text = "Wi-Fi"; traffic.Text = "↓ 140   ↑ 32 КБ/с";
        weather.Text = "+18°"; forecast.Text = "Москва · ясно";
        RenderThemes();
    }

    private void RenderThemes()
    {
        for (int i = 0; i < Themes.Length; i++)
        {
            settings = settings with { Theme = Themes[i], Motion = false };
            ApplyTheme();
            frame.Measure(new Size(492, 720));
            frame.Arrange(new Rect(0, 0, 492, frame.DesiredSize.Height));
            frame.UpdateLayout();
            var bitmap = new RenderTargetBitmap(492, (int)Math.Ceiling(frame.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(frame);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = File.Create(Path.Combine(AppContext.BaseDirectory, $"preview-{i}.png"));
            png.Save(stream);
        }
    }

    private async Task Refresh()
    {
        if (!panel.IsVisible) { timer.Stop(); return; }
        if (busy) return;
        busy = true;
        try
        {
            clock.Text = DateTime.Now.ToString("dddd, d MMMM  ·  HH:mm", System.Globalization.CultureInfo.GetCultureInfo("ru-RU"));
            var sample = monitor.Read();
            SetMetric(cpu, cpuBar, sample.Cpu);
            cpuDetail.Text = $"{Environment.ProcessorCount} логич. ядер";
            SetMetric(ram, ramBar, Percent(sample.Used, sample.Total));
            ramDetail.Text = Capacity(sample.Used, sample.Total);
            SetMetric(disk, diskBar, Percent(sample.DiskUsed, sample.DiskTotal));
            diskDetail.Text = $"{sample.Disk} {Capacity(sample.DiskUsed, sample.DiskTotal)}";
            try { (network.Text, traffic.Text) = monitor.Network(); }
            catch (System.Net.NetworkInformation.NetworkInformationException) { network.Text = "Сеть недоступна"; traffic.Text = "—"; }
            syncing = true;
            try
            {
                var level = MediaVolume.Access(selected?.Source);
                volume.IsEnabled = level.HasValue;
                if (!volume.IsMouseCaptureWithin) volume.Value = (level ?? 0) * 100;
            }
            catch { volume.IsEnabled = false; }
            finally { syncing = false; }
            if (DateTimeOffset.UtcNow >= nextWeather) _ = RefreshWeather();
            MediaReply reply = await media.Send("list");
            sessions = reply.Items ?? [];
            RenderMedia(reply.Error);
        }
        finally { busy = false; }
    }

    private static int? Percent(double used, double total) => total > 0 ? (int)Math.Round(100 * used / total) : null;
    private static string Capacity(double used, double total) => total > 0
        ? $"{used / 1073741824:0.#} / {total / 1073741824:0.#} ГиБ" : "—";
    private static void SetMetric(TextBlock label, ProgressBar bar, int? percent)
    {
        label.Text = percent is int value ? $"{value}%" : "—";
        bar.Value = percent ?? 0;
    }

    private async Task RefreshWeather()
    {
        int request = ++weatherRequest;
        string name = settings.City;
        nextWeather = DateTimeOffset.UtcNow.AddMinutes(15);
        forecast.Text = $"{name} · обновление";
        try
        {
            var result = await Weather.Read(name);
            if (request != weatherRequest) return;
            weather.Text = result.Temperature;
            forecast.Text = $"{name} · {result.Description}";
        }
        catch
        {
            if (request != weatherRequest) return;
            weather.Text = "—";
            forecast.Text = $"{name} · нет данных";
            nextWeather = DateTimeOffset.UtcNow.AddMinutes(3);
        }
    }

    private async Task ChangeCity()
    {
        string name = city.Text.Trim();
        if (name.Length < 2) { settingsStatus.Text = "Введите название города."; return; }
        settings = settings with { City = name };
        Save();
        weather.Text = "—";
        await RefreshWeather();
    }

    private sealed record MediaOption(Session Session, string Label);

    private void RenderMedia(string? error = null)
    {
        var options = sessions.Where(s => filter == "Все" || filter == CategoryOf(s))
            .OrderByDescending(s => s.Playing)
            .Select(s => new MediaOption(s, string.IsNullOrWhiteSpace(s.Title) ? SourceName(s.Source) : s.Title))
            .ToArray();
        var previousChoice = selected;
        var choice = options.FirstOrDefault(o => previousChoice is not null &&
            o.Session.Source == previousChoice.Source && o.Session.Title == previousChoice.Title)
            ?? options.FirstOrDefault(o => previousChoice is not null && o.Session.Source == previousChoice.Source)
            ?? options.FirstOrDefault();
        if (!sources.IsDropDownOpen)
        {
            syncing = true;
            sources.ItemsSource = options;
            sources.SelectedItem = choice;
            sources.IsEnabled = options.Length > 0;
            syncing = false;
        }
        selected = choice?.Session;
        UpdateControls(error);
    }

    private string CategoryOf(Session session) =>
        categories.TryGetValue((session.Source, session.Title), out var value) ? value :
            session.IsVideo ? "Видео" : session.IsMusic ? "Музыка" : "Авто";

    private void UpdateControls(string? error = null)
    {
        var s = selected;
        sources.Visibility = ShowWhen(sources.Items.Count > 1);
        trackTitle.Text = s == null ? "Ничего не играет" : string.IsNullOrWhiteSpace(s.Title) ? SourceName(s.Source) : s.Title;
        trackTitle.ToolTip = trackTitle.Text;
        coverTask = LoadCover(s);
        if (s is not null)
        {
            syncing = true;
            category.SelectedItem = categories.GetValueOrDefault((s.Source, s.Title)) ?? "Авто";
            syncing = false;
        }
        previous.IsEnabled = s?.Previous is true;
        next.IsEnabled = s?.Next is true;
        toggle.IsEnabled = s?.Toggle is true;
        toggle.Content = s?.Playing is true ? "Ⅱ" : "▶";
        position.IsEnabled = s is { Seek: true, Duration: > 0 };
        if (s is null)
        {
            if (position.IsMouseCaptureWithin) position.ReleaseMouseCapture();
            position.Value = 0;
            mediaInfo.Text = error is not null ? "Медиасессии Windows недоступны"
                : filter == "Все" ? "Запусти музыку или видео в приложении"
                : $"Нет сессий в разделе «{filter}». Проверь вкладку «Все».";
            return;
        }
        if (!position.IsMouseCaptureWithin)
        {
            position.Maximum = Math.Max(1, s.Duration);
            position.Value = Math.Clamp(s.Position, 0, position.Maximum);
        }
        string format = s.Duration >= 3600 ? @"h\:mm\:ss" : @"m\:ss";
        string time = s.Duration > 0 ? $" · {TimeSpan.FromSeconds(Math.Clamp(s.Position, 0, s.Duration)).ToString(format)} / {TimeSpan.FromSeconds(s.Duration).ToString(format)}" : "";
        string artist = string.IsNullOrWhiteSpace(s.Artist) ? "" : $" · {s.Artist}";
        string kind = CategoryOf(s) == "Авто" ? "" : $" · {CategoryOf(s)}";
        mediaInfo.Text = (string.IsNullOrWhiteSpace(s.Artist) ? SourceName(s.Source) : s.Artist) + time;
    }

    private static string SourceName(string source) => source.Split('!')[0].Split(".UserData")[0] switch
    {
        "Chrome" or "chrome.exe" => "Chrome", "MSEdge" or "msedge.exe" => "Edge",
        var appId => string.IsNullOrWhiteSpace(appId) ? "Медиаплеер" : appId.Split('_')[0]
    };

    private async Task<bool> MediaAction(string action, double seconds = 0)
    {
        if (busy || selected is not Session session) return false;
        busy = true;
        MediaReply reply;
        try { reply = await media.Send(action, session.Id, seconds); }
        finally { busy = false; }
        await Refresh();
        if (!reply.Ok) mediaInfo.Text = "Источник не выполнил команду";
        return reply.Ok;
    }

    private bool TrySetVolume(double percent)
    {
        try { return MediaVolume.Access(selected?.Source,(float)(percent/100)).HasValue; }
        catch { volume.IsEnabled = false; return false; }
    }

    private async Task RunCommand()
    {
        string message = input.Text.Trim();
        if (message.Length == 0) return;
        input.Clear();
        AddMessage("Ты", message);
        string command = message.ToLowerInvariant();
        string answer;
        if (command.StartsWith("громкость ", StringComparison.Ordinal) &&
            int.TryParse(command["громкость ".Length..].TrimEnd('%', ' '), out int n) && n is >= 0 and <= 100)
        {
            answer = TrySetVolume(n) ? $"Громкость приложения — {n}%." : "Устройство звука недоступно.";
            if (volume.IsEnabled) { syncing = true; volume.Value = n; syncing = false; }
        }
        else
        {
            answer = command switch
            {
                "система" => $"ЦП {cpu.Text}, память {ramDetail.Text}, диск {diskDetail.Text}.",
                "сеть" => $"{network.Text}. {traffic.Text}",
                "погода" => $"{weather.Text} · {forecast.Text}",
                "время" => DateTime.Now.ToString("HH:mm"),
                "пауза" => selected is null ? "В выбранной вкладке нет медиасессии." : !selected.Playing ? "Уже на паузе." :
                    await MediaAction("toggle") ? "Поставил на паузу." : "Не удалось поставить на паузу.",
                "играть" => selected is null ? "В выбранной вкладке нет медиасессии." : selected.Playing ? "Уже играет." :
                    await MediaAction("toggle") ? "Воспроизведение запущено." : "Не удалось запустить воспроизведение.",
                "дальше" => await MediaAction("next") ? "Переключил." : "Следующий элемент недоступен.",
                _ => "Доступные команды: система, сеть, погода, время, играть, пауза, дальше, громкость 0–100."
            };
        }
        AddMessage("UVAO", answer);
    }

    private void AddMessage(string author, string message)
    {
        var line = Label($"{author}  ·  {message}", 13);
        line.TextWrapping = TextWrapping.Wrap;
        line.TextTrimming = TextTrimming.None;
        line.Margin = new Thickness(5, 6, 9, 6);
        if (messages.Items.Count >= 100) messages.Items.RemoveAt(0);
        messages.Items.Add(line);
        messages.ScrollIntoView(line);
    }

    private static StackPanel Row() => new() { Orientation = Orientation.Horizontal };

    private static TextBlock Label(string text, double size, bool bold = false, bool subtle = false)
    {
        var label = new TextBlock { Text = text, FontSize = size, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        BindBrush(label, TextBlock.ForegroundProperty, subtle ? "Muted" : "Text");
        return label;
    }

    private static Button Button(string text, RoutedEventHandler action)
    {
        var button = new Button { Content = text, Margin = new Thickness(0, 0, 4, 0),
            Padding = new Thickness(9, 5, 9, 5), MinHeight = 29, Cursor = Cursors.Hand };
        button.SetResourceReference(FrameworkElement.StyleProperty, "UvaoButton");
        button.Click += action;
        return button;
    }

    private static TextBox Entry(string name)
    {
        var field = new TextBox { MinHeight = 31, Padding = new Thickness(6, 4, 6, 4) };
        AutomationProperties.SetName(field, name);
        BindBrush(field, Control.BackgroundProperty, "Surface");
        BindBrush(field, Control.ForegroundProperty, "Text");
        BindBrush(field, Control.BorderBrushProperty, "Line");
        return field;
    }

    private static Border Card(UIElement content)
    {
        var card = new Border { CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1),
            Padding = new Thickness(11), Margin = new Thickness(0, 0, 0, 8), Child = content };
        BindBrush(card, Border.BackgroundProperty, "Surface");
        BindBrush(card, Border.BorderBrushProperty, "Line");
        return card;
    }

    private static (TextBlock Value, TextBlock Detail) Tile(Grid grid, int column, string title)
    {
        var items = new StackPanel();
        var card = Card(items);
        Grid.SetColumn(card, column);
        grid.Children.Add(card);
        items.Children.Add(Label(title, 12, subtle: true));
        var value = Label("—", 19, true);
        var detail = Label("", 11, subtle: true);
        items.Children.Add(value);
        items.Children.Add(detail);
        return (value, detail);
    }

    private static (TextBlock, ProgressBar, TextBlock) Metric(Grid grid, int column, string title)
    {
        var items = new StackPanel { Margin = new Thickness(0, 0, column < 2 ? 3 : 0, 0) };
        Grid.SetColumn(items, column);
        grid.Children.Add(items);
        items.Children.Add(Label(title, 11, subtle: true));
        var value = Label("—", 15, true);
        var bar = new ProgressBar { Height = 4, Maximum = 100, Margin = new Thickness(0, 4, 0, 5), BorderThickness = new Thickness(0) };
        BindBrush(bar, Control.ForegroundProperty, "Accent");
        BindBrush(bar, Control.BackgroundProperty, "Line");
        var detail = Label("—", 10, subtle: true); detail.TextWrapping = TextWrapping.Wrap;
        var dial = new Grid { Width = 50, Height = 50, HorizontalAlignment = HorizontalAlignment.Left };
        var track = new System.Windows.Shapes.Ellipse { Margin = new Thickness(3), StrokeThickness = 4 };
        var arc = new System.Windows.Shapes.Path { StrokeThickness = 4, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
        BindBrush(track,System.Windows.Shapes.Shape.StrokeProperty,"Line");
        BindBrush(arc,System.Windows.Shapes.Shape.StrokeProperty,"Accent");
        bar.ValueChanged += (_,_) => {
            if (bar.Value <= 0) { arc.Data = null; return; }
            if (bar.Value >= 100) { arc.Data = new EllipseGeometry(new Point(25,25),20,20); return; }
            var angle = bar.Value*Math.PI/50;
            var geometry = new StreamGeometry();
            using (var ctx = geometry.Open()) {
                ctx.BeginFigure(new Point(25,5),false,false);
                ctx.ArcTo(new Point(25+20*Math.Sin(angle),25-20*Math.Cos(angle)),new Size(20,20),0,bar.Value>50,SweepDirection.Clockwise,true,false);
            }
            arc.Data = geometry;
        };
        dial.Children.Add(track); dial.Children.Add(arc);
        value.HorizontalAlignment = HorizontalAlignment.Center;
        dial.Children.Add(value); items.Children.Add(dial);
        items.Children.Add(detail);
        return (value, bar, detail);
    }

    private static void AddTabs(Panel row, string[] titles, string active, Action<string> change)
    {
        var group = Guid.NewGuid().ToString();
        foreach (string title in titles)
        {
            var radio = new RadioButton { GroupName = group, Content = title, IsChecked = title == active,
                Margin = new Thickness(0, 0, 4, 0), Padding = new Thickness(8, 4, 8, 4), Cursor = Cursors.Hand };
            if (titles[0] == "Обзор")
            {
                radio.Content = title switch { "Обзор" => "\uE80F", "Команды" => "\uE8BD", _ => "\uE713" };
                radio.FontFamily = new FontFamily("Segoe MDL2 Assets"); radio.ToolTip = title;
                AutomationProperties.SetName(radio,title); radio.Width = radio.Height = 30; radio.Padding = new Thickness(7);
            }
            radio.SetResourceReference(FrameworkElement.StyleProperty, "UvaoTab");
            radio.Checked += (_, _) => change(title);
            row.Children.Add(radio);
        }
    }

    internal static void BindBrush(FrameworkElement element, DependencyProperty property, string name) =>
        element.SetResourceReference(property, name);

    private void ApplyTheme()
    {
        string[] palette = settings.Theme switch
        {
            "Светлая" => ["#F5F2FB", "#FFFFFF", "#DCD3EB", "#272038", "#5C506F", "#7135B2", "#EBDEFA", "#9E55E0"],
            "Юля" => ["#172019", "#202B21", "#3B503D", "#F8EDD8", "#C2CBB0", "#F0B66A", "#37432B", "#EB9B4F"],
            _ => ["#151321", "#201C2D", "#39304D", "#F6EFFC", "#BCADCF", "#C795FE", "#35254D", "#AC72F4"]
        };
        string[] names = ["Base", "Surface", "Line", "Text", "Muted", "Accent", "Wash", "Glow"];
        var resources = new ResourceDictionary();
        for (int i = 0; i < names.Length; i++)
            resources[names[i]] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(palette[i]));
        frame.Resources = resources;
        var glow = (Color)ColorConverter.ConvertFromString(palette[7]);
        var background = (Color)ColorConverter.ConvertFromString(palette[1]);
        foreach (var icon in new[] { fog, emblem })
            icon.Configure(glow, background, settings.Theme == "Юля", settings.Motion && SystemParameters.ClientAreaAnimation);
    }

    private static Settings Load()
    {
        try
        {
            var stored = JsonSerializer.Deserialize<Settings>(File.ReadAllText(SettingsPath));
            if (stored is not null && Themes.Contains(stored.Theme) && !string.IsNullOrWhiteSpace(stored.City)) return stored;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (JsonException) { }
        return new();
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            string staging = SettingsPath + ".tmp";
            File.WriteAllText(staging, JsonSerializer.Serialize(settings));
            File.Move(staging, SettingsPath, true);
            settingsStatus.Text = "Настройки сохранены.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            settingsStatus.Text = "Не удалось сохранить настройки на диск.";
        }
    }

    public void Dispose()
    {
        timer.Stop();
        tray.Visible = false;
        tray.ContextMenuStrip?.Dispose();
        tray.Dispose();
        media.Dispose();
        fog.Stop();
        emblem.Stop();
    }
}
