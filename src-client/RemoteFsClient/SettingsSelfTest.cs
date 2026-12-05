using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace RemoteFsClient;

/// <summary>设置窗口的结构自检（`RemoteFsClient.exe --settings-selftest`）。
///
/// 目的只有一个：不靠人点界面就能证明"每一页都能显示、切页不串页、新加的「其他」
/// 页确实挂上了控件"。XAML 的结构错误（少一个 x:Name、事件名拼错、页签没加进导航）
/// 在编译期不一定报，只有窗口真正被构造时才会暴露 —— 而设置窗口是常驻服务里
/// 最容易被改坏又最难自动测的一块。
///
/// 不显示窗口、不写注册表：只构造 + 切页 + 读控件状态，然后关掉。
/// </summary>
internal static class SettingsSelfTest
{
    private static readonly List<string> Lines = new();

    private static void Say(string line)
    {
        Lines.Add(line);
        try { Console.WriteLine(line); } catch { }
    }

    private static int _fail, _pass;

    private static void Check(bool ok, string name, string detail = "")
    {
        if (ok) _pass++; else _fail++;
        Say($"  {(ok ? "PASS" : "FAIL")}  {name}{(detail.Length > 0 ? "   " + detail : "")}");
    }

    public static int Run()
    {
        Say($"== 设置窗口结构自检 {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        try
        {
            var w = new AppSettingsWindow();

            var pages = new (string Name, int Index, FrameworkElement Section)[]
            {
                ("通用", 0, w.SectionGeneral),
                ("缓存与编辑器", 1, w.SectionCaches),
                ("传输", 2, w.SectionDownload),
                ("文件关联", 3, w.SectionAssoc),
                ("WSL 优化", 4, w.SectionWsl),
                ("其他", 5, w.SectionOther),
            };

            Check(w.NavList.Items.Count == pages.Length, "导航页数量与页面数量一致",
                $"nav={w.NavList.Items.Count} pages={pages.Length}");

            foreach (var page in pages)
            {
                w.NavList.SelectedIndex = page.Index;
                bool visible = page.Section.Visibility == Visibility.Visible;
                bool othersHidden = pages.Where(p => p.Index != page.Index)
                                         .All(p => p.Section.Visibility != Visibility.Visible);
                Check(visible && othersHidden, $"切到「{page.Name}」只显示这一页",
                    $"visible={visible} othersHidden={othersHidden}");
            }

            // 「其他」页的三个控件必须真的存在且有文案 —— 少一个就是页签挂空。
            Check(w.StartupCheck.Content is string s1 && s1.Length > 0, "开机自启有标题");
            Check(w.CodexCheck.Content is string s2 && s2.Length > 0, "Codex 开关有标题");
            Check(!string.IsNullOrWhiteSpace(w.CodexStateText.Text), "Codex 状态有说明",
                w.CodexStateText.Text.Split('\n')[0]);
            Check(!string.IsNullOrWhiteSpace(w.CodexHint.Text), "Codex 说明文字非空");
            Check(!string.IsNullOrWhiteSpace(w.OtherHintText.Text), "页面说明文字非空");

            // 自启勾选必须与真实注册表一致（只读断言，不改用户设置）。
            Check(w.StartupCheck.IsChecked == Services.SelfIntegration.IsStartupEnabled(),
                "开机自启勾选与注册表一致",
                (w.StartupCheck.IsChecked == true ? "已勾选" : "未勾选"));

            w.Close();
        }
        catch (Exception ex)
        {
            Check(false, "构造设置窗口", ex.GetType().Name + ": " + ex.Message);
        }

        Say($"== 结果：{_pass} 通过，{_fail} 失败");
        try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "erf-settings-selftest.log"),
            string.Join(Environment.NewLine, Lines)); } catch { }
        return _fail == 0 ? 0 : 1;
    }
}
