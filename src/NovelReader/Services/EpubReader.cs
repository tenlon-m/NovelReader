using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using NovelReader.Services.Html;

namespace NovelReader.Services;

public class EpubContent
{
    public string Title { get; set; } = "";
    public string Author { get; set; } = "";
    public string Intro { get; set; } = "";
    public byte[]? Cover { get; set; }
    public List<(string Title, string Text)> Chapters { get; set; } = new();

    public static EpubContent Load(string path)
    {
        var result = new EpubContent();
        using var zip = ZipFile.OpenRead(path);

        // 1. container.xml
        var container = zip.GetEntry("META-INF/container.xml");
        string opfPath = "";
        if (container != null)
        {
            var doc = XDocument.Load(container.Open());
            var rootfile = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "rootfile");
            opfPath = rootfile?.Attribute("full-path")?.Value ?? "";
        }
        if (string.IsNullOrEmpty(opfPath))
            opfPath = zip.Entries.FirstOrDefault(e => e.FullName.EndsWith(".opf", StringComparison.OrdinalIgnoreCase))?.FullName ?? "";
        if (string.IsNullOrEmpty(opfPath))
            throw new InvalidDataException("EPUB 缺少 OPF 文件");

        var opfEntry = zip.GetEntry(opfPath) ?? throw new InvalidDataException("无法打开 OPF：" + opfPath);
        XDocument opf;
        using (var s = opfEntry.Open()) opf = XDocument.Load(s);

        var baseDir = Path.GetDirectoryName(opfPath)?.Replace('\\', '/') ?? "";

        result.Title = opf.Descendants().FirstOrDefault(e => e.Name.LocalName == "title")?.Value.Trim() ?? "";
        result.Author = opf.Descendants().FirstOrDefault(e => e.Name.LocalName == "creator")?.Value.Trim() ?? "";
        result.Intro = StripHtml(opf.Descendants().FirstOrDefault(e => e.Name.LocalName == "description")?.Value ?? "");

        // 2. manifest
        var manifest = new Dictionary<string, (string Href, string Media, string Props)>();
        foreach (var item in opf.Descendants().Where(e => e.Name.LocalName == "item"))
        {
            var id = item.Attribute("id")?.Value ?? "";
            var href = item.Attribute("href")?.Value ?? "";
            var media = item.Attribute("media-type")?.Value ?? "";
            var props = item.Attribute("properties")?.Value ?? "";
            if (id.Length > 0) manifest[id] = (href, media, props);
        }

        // 3. spine
        var spineIds = opf.Descendants().Where(e => e.Name.LocalName == "itemref")
            .Select(e => e.Attribute("idref")?.Value ?? "").Where(s => s.Length > 0).ToList();

        // 4. 目录
        var tocMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var navHref = manifest.Values.FirstOrDefault(v => (v.Props ?? "").Contains("nav", StringComparison.OrdinalIgnoreCase)).Href ?? "";
        if (navHref.Length > 0)
            ReadNavToc(zip, CombineZipPath(baseDir, navHref), baseDir, tocMap);
        if (tocMap.Count == 0)
        {
            var ncxHref = manifest.Values.FirstOrDefault(v => (v.Media ?? "").Contains("dtbncx", StringComparison.OrdinalIgnoreCase)).Href;
            if (string.IsNullOrEmpty(ncxHref))
                ncxHref = manifest.Values.FirstOrDefault(v => (v.Href ?? "").EndsWith(".ncx", StringComparison.OrdinalIgnoreCase)).Href;
            if (!string.IsNullOrEmpty(ncxHref))
                ReadNcx(zip, CombineZipPath(baseDir, ncxHref), tocMap);
        }

        // 5. 封面
        var coverMetaId = opf.Descendants().Where(e => e.Name.LocalName == "meta")
            .FirstOrDefault(e => (e.Attribute("name")?.Value ?? "").Equals("cover", StringComparison.OrdinalIgnoreCase))
            ?.Attribute("content")?.Value;
        string? coverHref = null;
        var coverItemHref = manifest.Values.FirstOrDefault(v => (v.Props ?? "").Contains("cover-image", StringComparison.OrdinalIgnoreCase)).Href ?? "";
        if (coverItemHref.Length > 0) coverHref = coverItemHref;
        else if (coverMetaId != null && manifest.TryGetValue(coverMetaId, out var cm)) coverHref = cm.Href;
        if (coverHref == null)
            coverHref = manifest.Values.FirstOrDefault(v => (v.Media ?? "").StartsWith("image/") &&
                ((v.Href ?? "").Contains("cover", StringComparison.OrdinalIgnoreCase) || (v.Props ?? "").Contains("cover"))).Href;

        if (!string.IsNullOrEmpty(coverHref))
        {
            var entry = zip.GetEntry(CombineZipPath(baseDir, coverHref));
            if (entry != null)
            {
                using var ms = new MemoryStream();
                using (var s = entry.Open()) s.CopyTo(ms);
                result.Cover = ms.ToArray();
            }
        }

        // 6. 正文
        int order = 0;
        foreach (var id in spineIds)
        {
            if (!manifest.TryGetValue(id, out var item)) continue;
            if (item.Media.Contains("image", StringComparison.OrdinalIgnoreCase)) continue;
            var entryPath = CombineZipPath(baseDir, item.Href);
            var entry = zip.GetEntry(entryPath);
            if (entry == null) continue;

            string html;
            using (var s = entry.Open())
            using (var ms = new MemoryStream())
            {
                s.CopyTo(ms);
                var bytes = ms.ToArray();
                var (enc, _) = Encodings.DetectHtml(bytes);
                html = enc.GetString(bytes);
            }

            var doc = HtmlParser.Parse(html);
            foreach (var bad in doc.Descendants().Where(n => n.Name is "script" or "style" or "head"))
                bad.Children.Clear();

            var text = TextUtil.CleanChapterText(doc.InnerText);
            if (text.Length < 15) continue;

            order++;
            var title = tocMap.TryGetValue(entryPath, out var t) ? t : "";
            if (string.IsNullOrWhiteSpace(title))
            {
                var heading = doc.Descendants().FirstOrDefault(n => (n.Name is "h1" or "h2" or "h3") && n.InnerText.Trim().Length > 0);
                title = heading?.InnerText.Trim() ?? "";
            }
            if (string.IsNullOrWhiteSpace(title)) title = $"第{order}节";

            // 去掉与标题重复的首行
            if (text.StartsWith(title + "\n")) text = text[(title.Length + 1)..].Trim();

            result.Chapters.Add((title.Length > 60 ? title[..60] : title, text));
        }

        if (result.Chapters.Count == 0)
            throw new InvalidDataException("EPUB 中没有可读取的正文");
        return result;
    }

    private static void ReadNavToc(ZipArchive zip, string navPath, string baseDir, Dictionary<string, string> map)
    {
        var entry = zip.GetEntry(navPath);
        if (entry == null) return;
        using var s = entry.Open();
        var doc = XDocument.Load(s);
        var nav = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "nav" &&
            ((string?)e.Attribute(XName.Get("type", "http://www.idpf.org/2007/ops")) == "toc" ||
             (string?)e.Attribute("type") == "toc"))
            ?? doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "nav");

        if (nav == null) return;
        foreach (var a in nav.Descendants().Where(e => e.Name.LocalName == "a"))
        {
            var href = a.Attribute("href")?.Value ?? "";
            var title = a.Value.Trim();
            if (href.Length == 0 || title.Length == 0) continue;
            var key = CombineZipPath(Path.GetDirectoryName(navPath)?.Replace('\\', '/') ?? baseDir, StripFragment(href));
            if (!map.ContainsKey(key)) map[key] = title;
        }
    }

    private static void ReadNcx(ZipArchive zip, string ncxPath, Dictionary<string, string> map)
    {
        var entry = zip.GetEntry(ncxPath);
        if (entry == null) return;
        using var s = entry.Open();
        var doc = XDocument.Load(s);
        var baseDir = Path.GetDirectoryName(ncxPath)?.Replace('\\', '/') ?? "";
        foreach (var point in doc.Descendants().Where(e => e.Name.LocalName == "navPoint"))
        {
            var label = point.Descendants().FirstOrDefault(e => e.Name.LocalName == "text")?.Value.Trim() ?? "";
            var src = point.Descendants().FirstOrDefault(e => e.Name.LocalName == "content")?.Attribute("src")?.Value ?? "";
            if (label.Length == 0 || src.Length == 0) continue;
            var key = CombineZipPath(baseDir, StripFragment(src));
            if (!map.ContainsKey(key)) map[key] = label;
        }
    }

    private static string StripFragment(string href)
    {
        int i = href.IndexOf('#');
        if (i >= 0) href = href[..i];
        i = href.IndexOf('?');
        if (i >= 0) href = href[..i];
        return Uri.UnescapeDataString(href);
    }

    public static string CombineZipPath(string baseDir, string href)
    {
        href = href.Replace('\\', '/');
        if (href.StartsWith("/")) href = href[1..];
        var parts = (string.IsNullOrEmpty(baseDir) ? href : baseDir + "/" + href).Split('/');
        var stack = new List<string>();
        foreach (var p in parts)
        {
            if (p.Length == 0 || p == ".") continue;
            if (p == "..") { if (stack.Count > 0) stack.RemoveAt(stack.Count - 1); }
            else stack.Add(p);
        }
        return string.Join("/", stack);
    }

    private static string StripHtml(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";
        if (!html.Contains('<')) return html.Trim();
        return HtmlParser.Parse(html).InnerText;
    }
}
