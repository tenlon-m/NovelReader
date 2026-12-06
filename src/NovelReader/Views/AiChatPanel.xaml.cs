using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using NovelReader.Models;
using NovelReader.Services;
using NovelReader.Services.Ai;

namespace NovelReader.Views;

public partial class AiChatPanel : UserControl
{
    public event Action<int, int>? JumpRequested;
    public event Action? CloseRequested;

    private static readonly AiClient Client = new();

    private Book? _book;
    private BookData _data = new();
    private int _index;
    private string _bookId = "";
    private readonly List<AiMessage> _history = new();
    private CancellationTokenSource? _cts;
    private bool _busy;

    public AiChatPanel()
    {
        InitializeComponent();
        ModelText.Text = App.Settings.GetActiveAi().Display;
    }

    public void Attach(Book book, BookData data, int chapterIndex)
    {
        ModelText.Text = App.Settings.GetActiveAi().Display;
        _data = data;
        _index = chapterIndex;

        if (_bookId == book.Id && _book != null)
        {
            _book = book;
            return;
        }

        _bookId = book.Id;
        _book = book;
        _history.Clear();
        MsgPanel.Children.Clear();
        _cts?.Cancel();

        AddAssistantText(
            $"我是墨阅的 AI 阅读助手，正在陪你读《{book.Title}》。\n\n" +
            "可以对我说：\n" +
            "· 总结这一章讲了什么\n" +
            "· 分析某个人物的动机\n" +
            "· 梳理全书主线与伏笔\n" +
            "· 在全书里查找某段情节");
    }

    public void AttachChapter(int index) => _index = index;

    public void FocusInput()
    {
        Dispatcher.BeginInvoke(new Action(() => InputBox.Focus()), DispatcherPriority.Input);
    }

    // ================= 交互 =================

    private void Send_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            _cts?.Cancel();
            return;
        }
        var text = InputBox.Text.Trim();
        if (text.Length == 0) return;
        InputBox.Clear();
        _ = AskAsync(text);
    }

    private void InputBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
        {
            e.Handled = true;
            if (_busy) return;
            var text = InputBox.Text.Trim();
            if (text.Length == 0) return;
            InputBox.Clear();
            _ = AskAsync(text);
        }
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        MsgPanel.Children.Clear();
        _history.Clear();
        if (_book != null)
            AddAssistantText($"对话已清空。继续读《{_book.Title}》吧，有问题随时问我。");
    }

    private void Close_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

    private async Task AskAsync(string question)
    {
        if (_book == null || _busy) return;
        AddUserText(question);
        var profile = App.Settings.GetActiveAi();
        var messages = BookAi.AskMessages(_book, _data, question, _history, profile.ContextChars);
        var answer = await StreamAsync(messages);

        if (!string.IsNullOrWhiteSpace(answer))
        {
            _history.Add(AiMessage.User(question));
            _history.Add(AiMessage.Assistant(answer));
            while (_history.Count > 8) _history.RemoveAt(0);
        }
    }

    // ================= 快捷功能 =================

    private void QuickSummary_Click(object sender, RoutedEventArgs e) => RunChapterTask("总结本章",
        "请用 220 字以内概括本章的主要情节，并列出出场人物、地点与关键信息。");

    private void QuickInterpret_Click(object sender, RoutedEventArgs e) => RunChapterTask("解读本章",
        "请解读本章：发生了什么、人物的动机与关系、埋下的伏笔或疑点，分点说明。");

    private void QuickCharacters_Click(object sender, RoutedEventArgs e) => RunAskTask("人物关系",
        "请梳理本书的主要人物及其关系（尽量依据目录与检索到的原文，不确定的请说明）。");

    private void QuickPlot_Click(object sender, RoutedEventArgs e) => RunAskTask("情节脉络",
        "请梳理本书的主线情节脉络，按阶段说明关键事件与转折。");

    private void QuickFind_Click(object sender, RoutedEventArgs e)
    {
        var q = InputBox.Text.Trim();
        if (q.Length == 0)
        {
            AddAssistantText("在下方输入框写下要查找的词句（人名、地名、台词都可以），再点“查找原文”。");
            FocusInput();
            return;
        }
        InputBox.Clear();
        _ = FindAsync(q);
    }

    private void QuickBook_Click(object sender, RoutedEventArgs e) => _ = RunBookSummaryAsync();

    private async void RunChapterTask(string label, string task)
    {
        if (_book == null || _busy) return;
        AddUserText(label);
        var messages = BookAi.ChapterMessages(_book, _data, _index, task);
        await StreamAsync(messages);
    }

    private async void RunAskTask(string label, string question)
    {
        if (_book == null || _busy) return;
        AddUserText(label);
        var profile = App.Settings.GetActiveAi();
        var messages = BookAi.AskMessages(_book, _data, question, Array.Empty<AiMessage>(), profile.ContextChars);
        var answer = await StreamAsync(messages);
        if (!string.IsNullOrWhiteSpace(answer))
        {
            _history.Add(AiMessage.User(question));
            _history.Add(AiMessage.Assistant(answer));
        }
    }

    private async Task RunBookSummaryAsync()
    {
        if (_book == null || _busy) return;

        AddUserText("全书概览");
        var cached = BookAi.LoadCachedSummary(_book);
        if (!string.IsNullOrWhiteSpace(cached))
        {
            AddAssistantText("（以下为上次生成的全书概览，已缓存）\n\n" + cached);
            return;
        }

        _busy = true;
        SetBusyUi(true);
        var content = AddBubble(false);
        content.Text = "正在抽样归纳全书，这可能需要几十秒…";

        var sb = new System.Text.StringBuilder();
        bool firstToken = true;
        var progress = new Progress<string>(m =>
        {
            if (firstToken) content.Text = m;
        });

        try
        {
            _cts = new CancellationTokenSource();
            await foreach (var token in BookAi.SummarizeBookAsync(_book, _data, 12, progress, _cts.Token))
            {
                if (firstToken)
                {
                    firstToken = false;
                    content.Text = "";
                }
                sb.Append(token);
                content.Text = sb.ToString() + "▌";
                ScrollToEndIfNearBottom();
            }
            content.Text = sb.ToString();
        }
        catch (OperationCanceledException)
        {
            content.Text = (sb.Length > 0 ? sb.ToString() : "已停止生成。");
        }
        catch (Exception ex)
        {
            content.Text = "全书概览生成失败：" + ex.Message + "\n\n可在「设置 → AI 模型」检查模型与连接。";
        }
        finally
        {
            _busy = false;
            SetBusyUi(false);
        }
    }

    private async Task FindAsync(string query)
    {
        if (_book == null) return;
        AddUserText("查找：" + query);
        var panel = AddBubble(false);

        List<SearchHit> hits;
        try
        {
            var book = _book;
            var data = _data;
            hits = await Task.Run(() => BookSearchService.Search(book, data, query, 40));
        }
        catch (Exception ex)
        {
            panel.Text = "搜索失败：" + ex.Message;
            return;
        }

        if (hits.Count == 0)
        {
            panel.Text = $"全书没有找到“{query}”。可以换个词，或让我根据情节帮你回忆。";
            return;
        }

        panel.Text = $"在全书找到 {hits.Count} 处“{query}”，点击可跳转：";
        panel.IsHitTestVisible = false;

        var list = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        foreach (var hit in hits.Take(12))
        {
            var btn = new Button
            {
                Style = (Style)FindResource("ListButton"),
                Tag = hit
            };
            var sp = new StackPanel();
            sp.Children.Add(new TextBlock
            {
                Text = hit.Location,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)FindResource("AccentBrush")
            });
            sp.Children.Add(new TextBlock
            {
                Text = hit.Snippet,
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 0),
                Foreground = (Brush)FindResource("TextMutedBrush")
            });
            btn.Content = sp;
            btn.Click += (_, _) => JumpRequested?.Invoke(hit.ChapterIndex, hit.Offset);
            list.Children.Add(btn);
        }

        var host = MsgPanel.Children[^1] as StackPanel;
        host?.Children.Add(list);
        ScrollToEnd();
    }

    // ================= 流式调用 =================

    private async Task<string> StreamAsync(List<AiMessage> messages)
    {
        _busy = true;
        SetBusyUi(true);
        var bubble = AddBubble(false);
        var sb = new System.Text.StringBuilder();
        var profile = App.Settings.GetActiveAi();

        try
        {
            _cts = new CancellationTokenSource();
            await foreach (var token in Client.ChatStreamAsync(profile, messages, _cts.Token))
            {
                sb.Append(token);
                bubble.Text = sb.ToString() + "▌";
                ScrollToEndIfNearBottom();
            }
            bubble.Text = sb.Length == 0 ? "（模型没有返回内容）" : sb.ToString();
        }
        catch (OperationCanceledException)
        {
            bubble.Text = (sb.Length > 0 ? sb.ToString() : "") + "\n（已停止）";
        }
        catch (Exception ex)
        {
            bubble.Text = "调用模型失败：" + ex.Message +
                          "\n\n请到「设置 → AI 模型」检查服务地址、模型名称，以及 Ollama / llama.cpp 是否已启动。";
        }
        finally
        {
            _busy = false;
            SetBusyUi(false);
            ScrollToEnd();
        }

        return sb.ToString();
    }

    private void SetBusyUi(bool busy)
    {
        SendButton.Content = busy ? "停止" : "发送";
    }

    // ================= 消息气泡 =================

    private void AddUserText(string text)
    {
        var host = NewMessageHost(true);
        var border = new Border
        {
            Background = (Brush)FindResource("AccentSoftBrush"),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(12, 9, 12, 9),
            HorizontalAlignment = HorizontalAlignment.Right,
            MaxWidth = 340,
            Child = new TextBox
            {
                Text = text,
                IsReadOnly = true,
                TextWrapping = TextWrapping.Wrap,
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                Foreground = (Brush)FindResource("TextBrush"),
                FontSize = 12.5,
                Padding = new Thickness(0),
                IsReadOnlyCaretVisible = false
            }
        };
        host.Children.Add(border);
        ScrollToEnd();
    }

    private void AddAssistantText(string text)
    {
        var tb = AddBubble(false);
        tb.Text = text;
        ScrollToEnd();
    }

    private TextBox AddBubble(bool user)
    {
        var host = NewMessageHost(user);
        var box = new TextBox
        {
            Text = "",
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Foreground = (Brush)FindResource("TextBrush"),
            FontSize = 12.5,
            Padding = new Thickness(0),
            IsReadOnlyCaretVisible = false
        };
        var border = new Border
        {
            Background = (Brush)FindResource("SurfaceBrush"),
            BorderBrush = (Brush)FindResource("BorderBrushSoft"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(12, 10, 12, 10),
            HorizontalAlignment = HorizontalAlignment.Left,
            MaxWidth = 366,
            Child = box
        };
        host.Children.Add(border);
        ScrollToEnd();
        return box;
    }

    private StackPanel NewMessageHost(bool user)
    {
        var host = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        host.Children.Add(new TextBlock
        {
            Text = user ? "你" : "AI",
            FontSize = 10,
            Margin = new Thickness(3, 0, 0, 4),
            HorizontalAlignment = user ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            Foreground = (Brush)FindResource("TextFaintBrush")
        });
        MsgPanel.Children.Add(host);
        return host;
    }

    private void ScrollToEnd()
    {
        Dispatcher.BeginInvoke(new Action(() => MsgScroll.ScrollToEnd()), DispatcherPriority.Background);
    }

    private void ScrollToEndIfNearBottom()
    {
        if (MsgScroll.VerticalOffset >= MsgScroll.ScrollableHeight - 80) ScrollToEnd();
    }
}
