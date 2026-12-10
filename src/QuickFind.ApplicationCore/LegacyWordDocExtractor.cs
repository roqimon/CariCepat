using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace QuickFind.ApplicationCore;

/// <summary>
/// Extracts readable text from legacy Microsoft Word (.doc) OLE2 Compound Binary files
/// by parsing the FAT, Directory, WordDocument stream, and Table stream (PlcPcd piece table).
/// </summary>
public static class LegacyWordDocExtractor
{
    private const uint EndOfChain = 0xFFFFFFFE;
    private const uint FreeSect = 0xFFFFFFFF;

    public static string? ExtractText(string path, int maxChars = 15000)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (fs.Length < 512) return null;

        byte[] data = new byte[fs.Length];
        int totalRead = 0;
        while (totalRead < data.Length)
        {
            int r = fs.Read(data, totalRead, data.Length - totalRead);
            if (r == 0) break;
            totalRead += r;
        }

        // Check OLE2 magic: D0 CF 11 E0 A1 B1 1A E1
        if (totalRead < 512 ||
            data[0] != 0xD0 || data[1] != 0xCF || data[2] != 0x11 || data[3] != 0xE0 ||
            data[4] != 0xA1 || data[5] != 0xB1 || data[6] != 0x1A || data[7] != 0xE1)
        {
            // Fallback: maybe it's RTF or plain text saved with .doc extension
            string head = Encoding.ASCII.GetString(data, 0, Math.Min(totalRead, 16));
            if (head.StartsWith("{\\rtf", StringComparison.OrdinalIgnoreCase))
            {
                return StripRtfBasic(Encoding.UTF8.GetString(data, 0, totalRead), maxChars);
            }
            return null;
        }

        ushort sectorShift = BitConverter.ToUInt16(data, 0x1E);
        int sectorSize = 1 << sectorShift;
        if (sectorSize < 512 || sectorSize > 65536) return null;

        uint firstDirSector = BitConverter.ToUInt32(data, 0x30);
        uint[] fat = ReadFat(data, sectorSize);
        if (fat.Length == 0) return null;

        byte[] dirBytes = ReadStream(data, fat, firstDirSector, sectorSize, -1);
        var entries = ParseDirectory(dirBytes);

        if (!entries.TryGetValue("WordDocument", out var wordDocEntry))
            return null;

        byte[] wordDoc = ReadStream(data, fat, wordDocEntry.StartSector, sectorSize, (int)wordDocEntry.Size);
        if (wordDoc.Length < 0x200) return null;

        // FIB flags at 0x0A: bit 0x0200 = fWhichTblStm (1 -> 1Table, 0 -> 0Table)
        ushort fibFlags = BitConverter.ToUInt16(wordDoc, 0x0A);
        string tableName = (fibFlags & 0x0200) != 0 ? "1Table" : "0Table";

        if (entries.TryGetValue(tableName, out var tableEntry))
        {
            byte[] tableStream = ReadStream(data, fat, tableEntry.StartSector, sectorSize, (int)tableEntry.Size);
            string? pieceText = ExtractViaPieceTable(wordDoc, tableStream, maxChars);
            if (!string.IsNullOrWhiteSpace(pieceText))
                return pieceText;
        }

        // Fallback: extract readable UTF-16LE / ASCII runs from WordDocument stream
        return ExtractFallbackRuns(wordDoc, maxChars);
    }

    private static uint[] ReadFat(byte[] data, int sectorSize)
    {
        int numFatSectors = BitConverter.ToInt32(data, 0x2C);
        if (numFatSectors <= 0 || numFatSectors > 4096) return Array.Empty<uint>();

        var fatList = new List<uint>(numFatSectors * (sectorSize / 4));
        int difatEntries = Math.Min(numFatSectors, 109);

        for (int i = 0; i < difatEntries; i++)
        {
            uint fatSector = BitConverter.ToUInt32(data, 0x4C + i * 4);
            if (fatSector == FreeSect || fatSector == EndOfChain) break;

            int offset = (int)((fatSector + 1) * (long)sectorSize);
            if (offset < 0 || offset + sectorSize > data.Length) continue;

            for (int j = 0; j < sectorSize; j += 4)
            {
                fatList.Add(BitConverter.ToUInt32(data, offset + j));
            }
        }

        return fatList.ToArray();
    }

    private static byte[] ReadStream(byte[] data, uint[] fat, uint startSector, int sectorSize, int expectedSize)
    {
        using var ms = new MemoryStream();
        uint sector = startSector;
        int guard = 0;
        int maxSectors = fat.Length + 1;

        while (sector != EndOfChain && sector != FreeSect && sector < fat.Length && guard++ < maxSectors)
        {
            int offset = (int)((sector + 1) * (long)sectorSize);
            if (offset < 0 || offset >= data.Length) break;

            int toCopy = Math.Min(sectorSize, data.Length - offset);
            ms.Write(data, offset, toCopy);

            if (expectedSize > 0 && ms.Length >= expectedSize)
                break;

            sector = fat[sector];
        }

        byte[] result = ms.ToArray();
        if (expectedSize > 0 && result.Length > expectedSize)
        {
            Array.Resize(ref result, expectedSize);
        }
        return result;
    }

    private readonly record struct DirEntry(uint StartSector, uint Size);

    private static Dictionary<string, DirEntry> ParseDirectory(byte[] dirBytes)
    {
        var result = new Dictionary<string, DirEntry>(StringComparer.OrdinalIgnoreCase);
        for (int offset = 0; offset + 128 <= dirBytes.Length; offset += 128)
        {
            byte type = dirBytes[offset + 0x42];
            if (type != 2) continue; // 2 = Stream

            ushort nameLen = BitConverter.ToUInt16(dirBytes, offset + 0x40);
            if (nameLen < 2 || nameLen > 64) continue;

            string name = Encoding.Unicode.GetString(dirBytes, offset, nameLen - 2);
            uint startSector = BitConverter.ToUInt32(dirBytes, offset + 0x74);
            uint size = BitConverter.ToUInt32(dirBytes, offset + 0x78);

            if (!result.ContainsKey(name))
                result[name] = new DirEntry(startSector, size);
        }
        return result;
    }

    private static string? ExtractViaPieceTable(byte[] wordDoc, byte[] tableStream, int maxChars)
    {
        if (wordDoc.Length < 0x1AA) return null;

        uint fcClx = BitConverter.ToUInt32(wordDoc, 0x01A2);
        uint lcbClx = BitConverter.ToUInt32(wordDoc, 0x01A6);
        if (lcbClx == 0 || fcClx + lcbClx > tableStream.Length) return null;

        int pos = (int)fcClx;
        int end = pos + (int)lcbClx;

        // Skip Prc blocks (clxt == 0x01)
        while (pos < end && tableStream[pos] == 0x01)
        {
            if (pos + 3 > end) return null;
            ushort cbGrpprl = BitConverter.ToUInt16(tableStream, pos + 1);
            pos += 3 + cbGrpprl;
        }

        // Expect Pcdt (clxt == 0x02)
        if (pos >= end || tableStream[pos] != 0x02 || pos + 5 > end)
            return null;

        uint lcb = BitConverter.ToUInt32(tableStream, pos + 1);
        pos += 5;
        if (pos + lcb > end || lcb < 16) return null;

        int n = (int)((lcb - 4) / 12);
        int cpStart = pos;
        int pcdStart = pos + (n + 1) * 4;

        var sb = new StringBuilder();
        for (int i = 0; i < n && sb.Length < maxChars; i++)
        {
            uint cp0 = BitConverter.ToUInt32(tableStream, cpStart + i * 4);
            uint cp1 = BitConverter.ToUInt32(tableStream, cpStart + (i + 1) * 4);
            int charCount = (int)(cp1 - cp0);
            if (charCount <= 0) continue;

            int pcdOffset = pcdStart + i * 8;
            if (pcdOffset + 8 > end) break;

            uint fc = BitConverter.ToUInt32(tableStream, pcdOffset + 2);
            bool isCompressed = (fc & 0x40000000) != 0;

            if (isCompressed)
            {
                int byteOffset = (int)((fc & ~0x40000000u) / 2);
                int len = Math.Min(charCount, wordDoc.Length - byteOffset);
                if (byteOffset < 0 || len <= 0) continue;

                for (int j = 0; j < len && sb.Length < maxChars; j++)
                {
                    AppendCleanChar(sb, (char)wordDoc[byteOffset + j]);
                }
            }
            else
            {
                int byteOffset = (int)fc;
                int len = Math.Min(charCount * 2, wordDoc.Length - byteOffset);
                if (byteOffset < 0 || len < 2) continue;

                for (int j = 0; j + 1 < len && sb.Length < maxChars; j += 2)
                {
                    char c = BitConverter.ToChar(wordDoc, byteOffset + j);
                    AppendCleanChar(sb, c);
                }
            }
        }

        string text = sb.ToString().Trim();
        return text.Length > 0 ? text : null;
    }

    private static void AppendCleanChar(StringBuilder sb, char c)
    {
        if (c == '\r' || c == '\v' || c == '\f')
        {
            sb.Append('\n');
        }
        else if (c == '\x07') // Word table cell/row marker
        {
            sb.Append('\t');
        }
        else if (c == '\t' || c == '\n' || c >= ' ')
        {
            // Skip Word field/object special chars (0x13, 0x14, 0x15, 0x01, etc. already < ' ')
            sb.Append(c);
        }
    }

    private static string? ExtractFallbackRuns(byte[] wordDoc, int maxChars)
    {
        var sb = new StringBuilder();
        var run = new StringBuilder();

        for (int i = 0; i < wordDoc.Length && sb.Length < maxChars; i++)
        {
            char c = (char)wordDoc[i];
            if ((c >= ' ' && c <= '~') || c == '\r' || c == '\n' || c == '\t')
            {
                run.Append(c == '\r' ? '\n' : c);
            }
            else
            {
                if (run.Length >= 8)
                {
                    sb.AppendLine(run.ToString().Trim());
                }
                run.Clear();
            }
        }

        string text = sb.ToString().Trim();
        return text.Length > 0 ? text : null;
    }

    private static string StripRtfBasic(string rtf, int maxChars)
    {
        var sb = new StringBuilder();
        int depth = 0;
        for (int i = 0; i < rtf.Length && sb.Length < maxChars; i++)
        {
            char c = rtf[i];
            if (c == '{') { depth++; continue; }
            if (c == '}') { depth--; continue; }
            if (c == '\\')
            {
                if (i + 1 < rtf.Length && (rtf[i + 1] == '\\' || rtf[i + 1] == '{' || rtf[i + 1] == '}'))
                {
                    sb.Append(rtf[++i]);
                    continue;
                }
                while (i + 1 < rtf.Length && char.IsLetter(rtf[i + 1])) i++;
                while (i + 1 < rtf.Length && (char.IsDigit(rtf[i + 1]) || rtf[i + 1] == '-')) i++;
                if (i + 1 < rtf.Length && rtf[i + 1] == ' ') i++;
                continue;
            }
            if (depth <= 1 && (c >= ' ' || c == '\n' || c == '\t'))
            {
                sb.Append(c);
            }
        }
        return sb.ToString().Trim();
    }
}
