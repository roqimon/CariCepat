namespace QuickFind.ApplicationCore.Models;

public sealed class DocumentContent
{
    public int ExtractorVersion { get; set; }
    public List<DocumentSection> Sections { get; set; } = new();
}

public sealed class DocumentSection
{
    public string Location { get; set; } = "";
    public int? PageNumber { get; set; }
    public string Text { get; set; } = "";
    public List<DocumentGlyph> Glyphs { get; set; } = new();
}

public sealed class DocumentGlyph
{
    public int Start { get; set; }
    public int Length { get; set; }
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
}

public sealed class DocumentMatch
{
    public int SectionIndex { get; set; }
    public string Location { get; set; } = "";
    public int? PageNumber { get; set; }
    public int Start { get; set; }
    public int Length { get; set; }
    public List<DocumentGlyph> Glyphs { get; set; } = new();
}
