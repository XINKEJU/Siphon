using System.Net;
using System.Text;

namespace Siphon.Core;

/// <summary>
/// P1：内置帮助文档。仓库 docs/*.md（打包后在 &lt;exe&gt;\Resources\docs）在
/// 应用内离线渲染，不依赖网络。渲染器是零依赖的 MarkdownLite，覆盖项目文档
/// 实际用到的语法子集（标题/列表/代码块/表格/引用/链接/强调）。
/// </summary>
public static class HelpDocs
{
    public sealed record HelpDocument(string FileName, string Title, string Path);

    /// <summary>候选目录：打包后的 Resources\docs、开发时的仓库 docs（向上回溯）。</summary>
    public static string? ResolveDocsDirectory()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "Resources", "docs"),
            Path.Combine(SiphonPaths.Root, "docs")
        };

        foreach (var candidate in candidates)
        {
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        // 开发时：从程序目录 / 当前目录向上回溯找 <repo>/docs。
        foreach (var start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            var current = Path.GetFullPath(start);
            for (var i = 0; i < 8 && current is not null; i++)
            {
                var candidate = Path.Combine(current, "docs");
                if (Directory.Exists(candidate))
                {
                    return candidate;
                }

                current = Path.GetDirectoryName(current);
            }
        }

        return null;
    }

    /// <summary>列出全部文档：docs/*.md（按文件名排序）+ 仓库根 README.md。</summary>
    public static IReadOnlyList<HelpDocument> List()
    {
        var list = new List<HelpDocument>();
        var docsDirectory = ResolveDocsDirectory();
        if (docsDirectory is not null)
        {
            foreach (var file in Directory.GetFiles(docsDirectory, "*.md").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                var text = TryRead(file);
                if (text is null)
                {
                    continue;
                }

                list.Add(new HelpDocument(Path.GetFileName(file), ExtractTitle(text, Path.GetFileName(file)), file));
            }
        }

        // 根 README：docs 目录的上级（开发时）或其父级（安装后无）。
        if (docsDirectory is not null)
        {
            var readme = Path.Combine(Path.GetDirectoryName(docsDirectory)!, "README.md");
            if (File.Exists(readme))
            {
                var text = TryRead(readme);
                if (text is not null)
                {
                    list.Add(new HelpDocument("README.md", ExtractTitle(text, "README.md"), readme));
                }
            }
        }

        return list;
    }

    /// <summary>渲染单篇文档为完整 HTML（含内嵌样式，跟随深浅色）。</summary>
    public static string RenderHtml(HelpDocument document, bool dark)
    {
        var text = TryRead(document.Path) ?? "";
        var body = MarkdownLite.ToHtml(text);
        var background = dark ? "#1c1c1c" : "#fafafa";
        var foreground = dark ? "#e8e8e8" : "#1a1a1a";
        var muted = dark ? "#9a9a9a" : "#6b6b6b";
        var codeBackground = dark ? "#2a2a2a" : "#f0f0f0";
        var border = dark ? "#3a3a3a" : "#e0e0e0";

        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE html><html><head><meta charset=\"utf-8\">");
        sb.Append("<style>body{font-family:'Segoe UI',sans-serif;background:").Append(background)
            .Append(";color:").Append(foreground).Append(";margin:24px auto;max-width:760px;line-height:1.6;font-size:14px}")
            .Append("h1,h2,h3{line-height:1.3}h1{font-size:24px;border-bottom:1px solid ").Append(border)
            .Append(";padding-bottom:8px}code{background:").Append(codeBackground)
            .Append(";padding:1px 5px;border-radius:4px;font-family:Consolas,monospace;font-size:13px}")
            .Append("pre{background:").Append(codeBackground).Append(";padding:12px;border-radius:8px;overflow-x:auto}")
            .Append("pre code{padding:0;background:transparent}")
            .Append("table{border-collapse:collapse;width:100%}th,td{border:1px solid ").Append(border)
            .Append(";padding:6px 10px;text-align:left}th{background:").Append(codeBackground).Append("}")
            .Append("blockquote{border-left:3px solid ").Append(border).Append(";margin:0;padding:2px 14px;color:").Append(muted).Append("}")
            .Append("a{color:#4a9eff}hr{border:none;border-top:1px solid ").Append(border).Append("}")
            .AppendLine("</style></head><body>");
        sb.Append(body);
        sb.AppendLine("</body></html>");
        return sb.ToString();
    }

    private static string? TryRead(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch
        {
            return null;
        }
    }

    private static string ExtractTitle(string text, string fallback)
    {
        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.TrimEnd('\r').Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            if (trimmed.StartsWith("# ", StringComparison.Ordinal))
            {
                return trimmed[2..].Trim();
            }

            // 文档开头不是标题（比如直接是 front-matter/正文）就停，用文件名。
            break;
        }

        return Path.GetFileNameWithoutExtension(fallback);
    }
}

/// <summary>
/// 零依赖 Markdown → HTML 子集渲染器（P1 帮助文档专用）。
/// 支持：ATX 标题、围栏代码块、无序/有序列表、引用、表格、水平线、
/// 行内 code / 粗体 / 斜体 / 链接。足够渲染项目自身的工程文档。
/// </summary>
public static class MarkdownLite
{
    public static string ToHtml(string markdown)
    {
        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        var html = new StringBuilder();
        var inFence = false;
        var fenceLanguage = "";
        var fenceBuffer = new StringBuilder();
        var listType = "";           // "ul" / "ol" / ""
        var inTable = false;
        var paragraph = new StringBuilder();

        void CloseParagraph()
        {
            if (paragraph.Length > 0)
            {
                html.Append("<p>").Append(RenderInline(paragraph.ToString())).AppendLine("</p>");
                paragraph.Clear();
            }
        }

        void CloseList()
        {
            if (listType.Length > 0)
            {
                html.Append("</").Append(listType).AppendLine(">");
                listType = "";
            }
        }

        void CloseTable()
        {
            if (inTable)
            {
                html.AppendLine("</tbody></table>");
                inTable = false;
            }
        }

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];

            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                if (inFence)
                {
                    html.Append("<pre><code>").Append(WebUtility.HtmlEncode(fenceBuffer.ToString())).AppendLine("</code></pre>");
                    fenceBuffer.Clear();
                    inFence = false;
                    fenceLanguage = "";
                }
                else
                {
                    CloseParagraph();
                    CloseList();
                    CloseTable();
                    inFence = true;
                    fenceLanguage = line.Trim()[3..].Trim();
                }

                continue;
            }

            if (inFence)
            {
                fenceBuffer.AppendLine(line);
                continue;
            }

            var trimmed = line.Trim();

            if (trimmed.Length == 0)
            {
                CloseParagraph();
                CloseList();
                CloseTable();
                continue;
            }

            // ATX 标题。
            var heading = 0;
            while (heading < trimmed.Length && trimmed[heading] == '#')
            {
                heading++;
            }

            if (heading is >= 1 and <= 6 && heading < trimmed.Length && trimmed[heading] == ' ')
            {
                CloseParagraph();
                CloseList();
                CloseTable();
                html.Append("<h").Append(heading).Append('>')
                    .Append(RenderInline(trimmed[(heading + 1)..].Trim()))
                    .Append("</h").Append(heading).AppendLine(">");
                continue;
            }

            // 水平线。
            if (trimmed is "---" or "***" or "___")
            {
                CloseParagraph();
                CloseList();
                CloseTable();
                html.AppendLine("<hr>");
                continue;
            }

            // 表格：当前行含 |，下一行是分隔行（|---|---|）。
            if (trimmed.Contains('|') && i + 1 < lines.Length && IsTableDivider(lines[i + 1].Trim()))
            {
                CloseParagraph();
                CloseList();
                html.AppendLine("<table><thead><tr>");
                foreach (var cell in SplitTableRow(trimmed))
                {
                    html.Append("<th>").Append(RenderInline(cell)).AppendLine("</th>");
                }

                html.AppendLine("</tr></thead><tbody>");
                inTable = true;
                i++; // 吃掉分隔行。
                continue;
            }

            if (inTable && trimmed.Contains('|'))
            {
                html.Append("<tr>");
                foreach (var cell in SplitTableRow(trimmed))
                {
                    html.Append("<td>").Append(RenderInline(cell)).Append("</td>");
                }

                html.AppendLine("</tr>");
                continue;
            }

            CloseTable();

            // 列表。
            if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal))
            {
                CloseParagraph();
                if (listType != "ul")
                {
                    CloseList();
                    html.AppendLine("<ul>");
                    listType = "ul";
                }

                html.Append("<li>").Append(RenderInline(trimmed[2..].Trim())).AppendLine("</li>");
                continue;
            }

            var ordered = MatchOrderedItem(trimmed);
            if (ordered is not null)
            {
                CloseParagraph();
                if (listType != "ol")
                {
                    CloseList();
                    html.AppendLine("<ol>");
                    listType = "ol";
                }

                html.Append("<li>").Append(RenderInline(ordered)).AppendLine("</li>");
                continue;
            }

            CloseList();

            // 引用。
            if (trimmed.StartsWith(">"))
            {
                CloseParagraph();
                html.Append("<blockquote>").Append(RenderInline(trimmed.TrimStart('>').Trim())).AppendLine("</blockquote>");
                continue;
            }

            paragraph.Append(trimmed).Append(' ');
        }

        CloseParagraph();
        CloseList();
        CloseTable();
        return html.ToString();
    }

    private static bool IsTableDivider(string line)
        => line.Length > 0 && line.Replace("|", "").Replace("-", "").Replace(" ", "").Replace(":", "").Length == 0;

    private static string[] SplitTableRow(string line)
        => line.Trim().TrimStart('|').TrimEnd('|').Split('|').Select(c => c.Trim()).ToArray();

    private static string? MatchOrderedItem(string trimmed)
    {
        var dot = trimmed.IndexOf('.');
        if (dot is > 0 and <= 4 && dot + 1 < trimmed.Length && trimmed[dot + 1] == ' ')
        {
            return trimmed[(dot + 2)..].Trim();
        }

        return null;
    }

    /// <summary>行内元素：转义 → code → 链接 → 粗体 → 斜体。</summary>
    private static string RenderInline(string text)
    {
        var escaped = WebUtility.HtmlEncode(text);

        // 行内 code 先切出来保护，避免里面的 * [ 被二次解析。
        var codes = new List<string>();
        escaped = System.Text.RegularExpressions.Regex.Replace(escaped, "`([^`]+)`", _ =>
        {
            codes.Add($"<code>{_.Groups[1].Value}</code>");
            return "\u0001" + (codes.Count - 1) + "\u0001";
        });

        escaped = System.Text.RegularExpressions.Regex.Replace(
            escaped, @"\[([^\]]+)\]\(([^)\s]+)\)", "<a href=\"$2\">$1</a>");
        escaped = System.Text.RegularExpressions.Regex.Replace(escaped, @"\*\*([^*]+)\*\*", "<strong>$1</strong>");
        escaped = System.Text.RegularExpressions.Regex.Replace(escaped, @"(?<!\*)\*([^*\s][^*]*)\*(?!\*)", "<em>$1</em>");

        for (var i = 0; i < codes.Count; i++)
        {
            escaped = escaped.Replace("\u0001" + i + "\u0001", codes[i]);
        }

        return escaped;
    }
}
