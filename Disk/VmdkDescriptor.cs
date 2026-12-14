using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using DiskPlugin;

namespace MnxDisk;

internal sealed record VmdkExtentSpec(string Access, long Sectors, string Kind, string Filename, long OffsetSectors, int Line);

/// <summary>Parses descriptor text while retaining comments and unknown metadata for rewrites.</summary>
internal sealed class VmdkDescriptor {
    private static readonly Regex ExtentPattern = new Regex("^\\s*(RW|RDONLY|NOACCESS)\\s+([0-9]+)\\s+(FLAT|SPARSE)\\s+\"([^\"]+)\"(?:\\s+([0-9]+))?\\s*(?:#.*)?$", RegexOptions.CultureInvariant);
    private static readonly Regex PropertyPattern = new Regex("^\\s*([^#=\\s]+)\\s*=\\s*(.*?)\\s*(?:#.*)?$", RegexOptions.CultureInvariant);
    private readonly string[] lines;
    private readonly string newline;
    internal IReadOnlyList<VmdkExtentSpec> Extents { get; }
    internal uint Cid { get; }
    private readonly int cidLine;
    internal bool AllowsEdits => Extents.All(extent => extent.Access == "RW")
        && !lines.Any(line => line.Contains("changeTrack", StringComparison.OrdinalIgnoreCase));

    private VmdkDescriptor(string[] lines, string newline, List<VmdkExtentSpec> extents, uint cid, int cidLine) {
        this.lines = lines;
        this.newline = newline;
        Extents = extents;
        Cid = cid;
        this.cidLine = cidLine;
        }

    internal static VmdkDescriptor Parse(string text) {
        if (text.Length > 1024 * 1024) {
            throw new InvalidDataException("The VMDK descriptor exceeds the 1 MiB limit.");
            }
        // QEMU and VMware may reserve a sector-aligned descriptor buffer. Only
        // terminal padding is permitted; NULs within actual text remain invalid.
        text = text.TrimEnd('\0');
        if (text.Contains('\0')) {
            throw new InvalidDataException("The VMDK descriptor is too large or contains embedded NUL bytes.");
            }
        string newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        string[] lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).TrimStart('\ufeff').Split('\n');
        List<VmdkExtentSpec> extents = new List<VmdkExtentSpec>();
        Dictionary<string, (string Value, int Line)> properties = new Dictionary<string, (string, int)>(StringComparer.Ordinal);
        for (int index = 0; index < lines.Length; index++) {
            string line = lines[index].Trim();
            if (line.Length == 0 || line.StartsWith('#')) {
                continue;
                }
            Match extent = ExtentPattern.Match(line);
            if (extent.Success) {
                long sectors = long.Parse(extent.Groups[2].Value, CultureInfo.InvariantCulture);
                long offset = extent.Groups[5].Success ? long.Parse(extent.Groups[5].Value, CultureInfo.InvariantCulture) : 0;
                string filename = extent.Groups[4].Value;
                if (sectors <= 0 || sectors > (1L << 32) || offset < 0 || offset > (1L << 32)
                    || extents.Count >= 128 || filename.Any(character => char.IsControl(character) || character is '/' or '\\' or ':' or '"')
                    || filename is "." or ".." || Path.IsPathRooted(filename)) {
                    throw new InvalidDataException("Invalid VMDK extent geometry or sibling filename.");
                    }
                if (extent.Groups[3].Value == "SPARSE" && offset != 0) {
                    throw new NotSupportedException("Sparse VMDK extents cannot use a flat-sector offset.");
                    }
                if (extent.Groups[1].Value == "NOACCESS") {
                    throw new NotSupportedException("NOACCESS VMDK extents are unsupported.");
                    }
                extents.Add(new VmdkExtentSpec(extent.Groups[1].Value, sectors, extent.Groups[3].Value, filename, offset, index));
                continue;
                }
            Match property = PropertyPattern.Match(line);
            if (!property.Success || !properties.TryAdd(property.Groups[1].Value, (property.Groups[2].Value.Trim('"'), index))) {
                throw new NotSupportedException("Unsupported or duplicate VMDK descriptor line: " + line);
                }
            }
        if (properties.Keys.Any(key => key.Contains("encrypt", StringComparison.OrdinalIgnoreCase))) {
            throw new NotSupportedException("Encrypted VMDK descriptors are unsupported.");
            }
        if (!properties.TryGetValue("version", out (string Value, int Line) version) || version.Value is not ("1" or "2" or "3")
            || !properties.TryGetValue("CID", out (string Value, int Line) cid)
            || !uint.TryParse(cid.Value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint identifier)
            || !properties.TryGetValue("parentCID", out (string Value, int Line) parent)
            || !parent.Value.Equals("ffffffff", StringComparison.OrdinalIgnoreCase) || properties.ContainsKey("parentFileNameHint")
            || extents.Count == 0) {
            throw new NotSupportedException("The VMDK descriptor is incomplete or requires an unsupported parent/snapshot chain.");
            }
        return new VmdkDescriptor(lines, newline, extents, identifier, cid.Line);
        }

    internal string WithChanges(IReadOnlyDictionary<string, string>? filenames) {
        string[] changed = (string[])lines.Clone();
        string cidText = changed[cidLine];
        int firstDigit = cidText.IndexOf('=') + 1;
        while (firstDigit < cidText.Length && (char.IsWhiteSpace(cidText[firstDigit]) || cidText[firstDigit] == '"')) {
            firstDigit++;
            }
        int lastDigit = firstDigit;
        while (lastDigit < cidText.Length && Uri.IsHexDigit(cidText[lastDigit])) {
            lastDigit++;
            }
        changed[cidLine] = cidText[..firstDigit] + Random.Shared.NextInt64(0, 1L << 32).ToString("x8", CultureInfo.InvariantCulture) + cidText[lastDigit..];
        if (filenames is not null) {
            foreach (VmdkExtentSpec extent in Extents) {
                string filename = filenames[extent.Filename];
                string original = changed[extent.Line];
                int start = original.IndexOf('"') + 1;
                int end = original.IndexOf('"', start);
                changed[extent.Line] = original[..start] + filename + original[end..];
                }
            }
        return string.Join(newline, changed);
        }

    internal static string Resolve(string descriptorPath, string filename) {
        string path = ArchivePaths.AbsoluteFile(Path.Combine(Path.GetDirectoryName(descriptorPath)!, filename));
        if (!ArchivePaths.DiskComparer.Equals(Path.GetDirectoryName(path), Path.GetDirectoryName(descriptorPath))
            || ArchivePaths.DiskComparer.Equals(path, descriptorPath)) {
            throw new InvalidDataException("VMDK extents must be separate sibling files.");
            }
        ArchivePaths.CheckFile(path);
        return path;
        }
    }
