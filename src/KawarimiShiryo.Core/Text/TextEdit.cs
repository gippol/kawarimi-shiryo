using System.Text;

namespace KawarimiShiryo.Core.Text;

/// <summary>テキスト片の中の置換1件。位置は原文（＝正規化後）の位置。</summary>
public sealed record TextEdit(int Start, int Length, string Replacement)
{
    public int End => Start + Length;
}

public static class TextEditApplier
{
    /// <summary>重なりの無い編集を位置順に並べる（重なったものは先に来た方を残す）。</summary>
    public static List<TextEdit> Normalize(IEnumerable<TextEdit> edits)
    {
        var result = new List<TextEdit>();
        var lastEnd = -1;
        foreach (var e in edits.OrderBy(e => e.Start).ThenByDescending(e => e.Length))
        {
            if (e.Length <= 0 || e.Start < lastEnd)
            {
                continue;
            }

            result.Add(e);
            lastEnd = e.End;
        }

        return result;
    }

    public static string Apply(string text, IReadOnlyList<TextEdit> edits)
    {
        if (edits.Count == 0)
        {
            return text;
        }

        var sb = new StringBuilder(text.Length);
        var pos = 0;
        foreach (var e in edits)
        {
            sb.Append(text, pos, e.Start - pos);
            sb.Append(e.Replacement);
            pos = e.End;
        }

        sb.Append(text, pos, text.Length - pos);
        return sb.ToString();
    }

    /// <summary>
    /// 複数の要素（Word のラン等）を連結した文字列への編集を、各要素へ書き戻す形に分配する。
    /// 置換後の文字列は、置換範囲の先頭文字を持つ要素に入れる（その要素の書式になる）。
    /// </summary>
    public static string[] Distribute(IReadOnlyList<string> parts, IReadOnlyList<TextEdit> edits)
    {
        var count = parts.Count;
        var starts = new int[count];
        var total = 0;
        for (var i = 0; i < count; i++)
        {
            starts[i] = total;
            total += parts[i].Length;
        }

        var combined = string.Concat(parts);
        var builders = new StringBuilder[count];
        for (var i = 0; i < count; i++)
        {
            builders[i] = new StringBuilder(parts[i].Length);
        }

        var editIdx = 0;
        var pos = 0;
        var elem = 0;
        while (pos < combined.Length)
        {
            while (elem < count - 1 && pos >= starts[elem] + parts[elem].Length)
            {
                elem++;
            }

            if (editIdx < edits.Count && pos == edits[editIdx].Start)
            {
                builders[elem].Append(edits[editIdx].Replacement);
                pos = edits[editIdx].End;
                editIdx++;
                continue;
            }

            var nextStop = editIdx < edits.Count ? edits[editIdx].Start : combined.Length;
            var elemEnd = starts[elem] + parts[elem].Length;
            var copyEnd = Math.Min(nextStop, elemEnd);
            builders[elem].Append(combined, pos, copyEnd - pos);
            pos = copyEnd;
        }

        var result = new string[count];
        for (var i = 0; i < count; i++)
        {
            result[i] = builders[i].ToString();
        }

        return result;
    }
}
