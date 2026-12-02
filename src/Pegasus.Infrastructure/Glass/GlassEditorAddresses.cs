using System.Globalization;
using System.Text;

namespace Pegasus.Infrastructure.Glass;

/// <summary>
/// Every address the editor client asks for once a session key is known,
/// each in the exact form the editor's own pages were seen to ask for it:
/// the parameters in the same order, the same values left unencoded, and a
/// time stamp where the page adds one. The time comes from the injected
/// clock so a test can fix it.
/// </summary>
internal sealed class GlassEditorAddresses(GlassEditorSession session, TimeProvider timeProvider)
{
    /// <summary>The special list's own group and exclusion, as the editor's graph page asks for them.</summary>
    private const string SpecialListGroup = "SS-FREEPART";

    private string Q => "ksid=" + session.Key;

    /// <summary>
    /// The editor's main frame (<c>acofr.php</c>), which the editor's other
    /// pages name as where they were asked from.
    /// </summary>
    public string Frame =>
        session.BaseAddress + "acofr.php?" + Q + "&url0=" + Escape(session.Url0)
        + "&noacd=1&thsep=%2C&html5svg=1&ieversion=6";

    /// <summary>The estimate's positions (<c>selected.php</c>), stamped in seconds.</summary>
    public string Selected() =>
        session.BaseAddress + "selected.php?" + Q + "&dummy=" + Seconds() + "&html5svg=1&win7=1&actFrame3=1";

    /// <summary>
    /// The special-operation list (<c>list_1G.php</c>) as the editor's graph
    /// page first asks for it, with the editor's group list.
    /// </summary>
    public string SpecialList(string groups) =>
        session.BaseAddress + "list_1G.php?" + Q + "&cml=A&html5svg=1&tcode=" + SpecialListGroup + "&exclk=AC&ds="
        + groups + "&win7=1";

    /// <summary>
    /// One of the Additional lists (<c>list_1G.php</c>) as the editor
    /// asks for it when a person opens its group in the tree after the free
    /// positions parts (walk #1146, #1223, #1237, #1294; r #638): the
    /// editor's group list, and the groups opened, the free positions parts
    /// first.
    /// </summary>
    public string AdditionalList(string group) =>
        session.BaseAddress + "list_1G.php?" + Q + "&cml=A&ds=" + AdditionalGroups + "&html5svg=1&win7=1&tcode="
        + SpecialListGroup + "|" + group;

    /// <summary>The editor's Additional group list, as every capture's <c>list_1G.php</c> address carries it.</summary>
    private const string AdditionalGroups = "DS-AUXWORK-702|SS-FREEPAINT|SS-FREEPART|SS-SPECMET|SS-SPECPL";

    /// <summary>
    /// The vehicle's part list (<c>list.php</c>, about 2 MB), with the
    /// editor's group list in its address as the graph page asks for it.
    /// </summary>
    public string PartList(string groups) =>
        session.BaseAddress + "list.php?" + Q + "&cml=C&html5svg=1&ds=" + groups + "&win7=1";

    /// <summary>One position's record (<c>mcode.php</c>).</summary>
    public string Position(string id) => session.BaseAddress + "mcode.php?" + Q + "&partid=" + id + "&mcode=";

    /// <summary>
    /// Glass's calculation (<c>report.php</c>), as the editor's top bar asks
    /// for it when Calculation is pressed (<c>navtop.php</c>'s
    /// <c>LoadCalc( '&amp;calcid=0' )</c>; capture of 18 November 2026),
    /// stamped in milliseconds.
    /// </summary>
    public string Calculation() =>
        session.BaseAddress + "report.php?" + Q + "&cml=C&calcid=0&dummy=" + Milliseconds();

    /// <summary>The equipment map of one row of the part list.</summary>
    public string Equipment(string row) => Service("rowid=" + row + "&reqcritmap3=1");

    /// <summary>
    /// An equipment answer stored for the vehicle, as the list's own
    /// <c>saveCritToKernel</c> sends it: <c>code|0 or 1|1</c> for each option
    /// Glass's keeps, joined by bars, <c>encodeURIComponent</c>-encoded
    /// (glasses7 #519, r18 #987).
    /// </summary>
    public string StoreEquipment(string answer) =>
        Service("globcrit=" + EncodeUriComponent(answer) + "&updatecrit2g=1");

    /// <summary>A dialog page: <c>comp.php</c> or <c>part.php</c>, for rows or a code, in a mode (<c>C</c> or <c>A</c>).</summary>
    public string Dialog(string page, string rows, string mode) =>
        session.BaseAddress + page + "?" + Q + "&mcode=" + rows + "&cml=" + mode
        + "&dialogCodePage=iso-8859-1&dummy=" + Milliseconds();

    /// <summary>
    /// Renew's old-for-new window, as the dialog's OpenOldfrnewWindow
    /// asks for it: <c>oldfrnew.php</c> with the parameters
    /// <see cref="GlassEditorDialogs.OldForNewParameters"/> reads from the
    /// dialog (walk #916, n #731).
    /// </summary>
    public string OldForNew(string parameters) =>
        session.BaseAddress + "oldfrnew.php?" + Q + parameters + "&dialogCodePage=iso-8859-1&dummy=" + Milliseconds();

    /// <summary>
    /// The dialog of a part with its paint already on the estimate, as the
    /// editor's <c>OpenCompDialogWindow( 1, '', Partid )</c> asks for it
    /// (19 November 2026, #848).
    /// </summary>
    public string OpenComposite(string id) =>
        session.BaseAddress + "comp.php?" + Q + "&partid=" + id + "&cml=C&dialogCodePage=iso-8859-1&dummy=" + Milliseconds();

    /// <summary>
    /// The dialog of a paint position of its own already on the estimate
    /// (<c>lack.php</c>), as the list's <c>OpenSimpleDialogWindow( "lack", Partid )</c>
    /// asks for it.
    /// </summary>
    public string OpenPaint(string id) =>
        session.BaseAddress + "lack.php?" + Q + "&cml=C&partid=" + id + "&dialogCodePage=iso-8859-1&dummy=" + Milliseconds();

    /// <summary>The dialog of a position by the page the editor's list opens for it: <c>part</c>, <c>comp</c> or <c>lack</c>.</summary>
    public string OpenOnEstimate(string page, string id) => page switch
    {
        "comp" => OpenComposite(id),
        "lack" => OpenPaint(id),
        _ => OpenPosition(id),
    };

    /// <summary>The dialog of a position already on the estimate (<c>part.php</c>, as its <c>OpenSimpleDialogWindow</c> asks for it, #795).</summary>
    public string OpenPosition(string id) =>
        session.BaseAddress + "part.php?" + Q + "&cml=C&partid=" + id + "&dialogCodePage=iso-8859-1&dummy=" + Milliseconds();

    /// <summary>
    /// The paint list (<c>list_paint.php</c>), as the editor loads it (#412):
    /// its paint areas' levels, which the quick repair panel reads.
    /// </summary>
    public string PaintList() => session.BaseAddress + "list_paint.php?" + Q + "&cml=L&html5svg=1&win7=1";

    /// <summary>
    /// A quick repair panel command, as the editor's AcoCommand sends
    /// it: <c>service.php</c> with the command and <c>=1</c>
    /// (<c>…&amp;addpart2g=1</c>); a space is sent as <c>%20</c>, as a
    /// browser sends it.
    /// </summary>
    public string Panel(string command) => Service(command.Replace(" ", "%20", StringComparison.Ordinal) + "=1");

    /// <summary>The removal of a position already on the estimate.</summary>
    public string Remove(string id) =>
        session.BaseAddress + "compproc.php?" + Q + "&cml=C&partid=" + id + "&dummy=" + Milliseconds();

    /// <summary>
    /// The first step of Save and Exit: this request saves, and its answer
    /// tells the editor to close.
    /// </summary>
    public string Save() => Service("savexit=1");

    /// <summary>The second step of Save and Exit: the page that sends the window back through the launch page.</summary>
    public string Close =>
        session.BaseAddress + "close.php?" + Q + "&url0=" + EncodeUriComponent(session.Url0) + "&dosave=1";

    private string Service(string rest) =>
        session.BaseAddress + "service.php?" + Q + "&html5svg=1&nationscodepage=iso-8859-1&" + rest
        + "&dummy=" + Milliseconds();

    private string Milliseconds() =>
        timeProvider.GetUtcNow().ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);

    private string Seconds() =>
        timeProvider.GetUtcNow().ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// JavaScript's <c>escape</c>: letters, digits and <c>@*_+-./</c> as they
    /// are, any other character below 256 as upper-case <c>%XX</c> and any
    /// above as <c>%uXXXX</c>. It is not <see cref="Uri.EscapeDataString"/>.
    /// </summary>
    public static string Escape(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var escaped = new StringBuilder(text.Length);
        foreach (var character in text)
        {
            if (char.IsAsciiLetterOrDigit(character) || character is '@' or '*' or '_' or '+' or '-' or '.' or '/')
            {
                escaped.Append(character);
            }
            else if (character < 256)
            {
                escaped.Append('%').Append(((int)character).ToString("X2", CultureInfo.InvariantCulture));
            }
            else
            {
                escaped.Append("%u").Append(((int)character).ToString("X4", CultureInfo.InvariantCulture));
            }
        }

        return escaped.ToString();
    }

    /// <summary>
    /// JavaScript's <c>unescape</c>, the inverse of <see cref="Escape"/>:
    /// <c>%uXXXX</c> and <c>%XX</c> become the character they name, and any
    /// other character, a plus or a percent sign that starts neither,
    /// stays as it is. It is not <see cref="Uri.UnescapeDataString(string)"/>,
    /// which reads the escapes as UTF-8.
    /// </summary>
    public static string Unescape(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var unescaped = new StringBuilder(text.Length);
        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] == '%' && index + 5 < text.Length && text[index + 1] == 'u'
                && IsHex(text.AsSpan(index + 2, 4)))
            {
                unescaped.Append((char)int.Parse(text.AsSpan(index + 2, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                index += 5;
            }
            else if (text[index] == '%' && index + 2 < text.Length && IsHex(text.AsSpan(index + 1, 2)))
            {
                unescaped.Append((char)int.Parse(text.AsSpan(index + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                index += 2;
            }
            else
            {
                unescaped.Append(text[index]);
            }
        }

        return unescaped.ToString();
    }

    private static bool IsHex(ReadOnlySpan<char> digits)
    {
        foreach (var digit in digits)
        {
            if (!char.IsAsciiHexDigit(digit))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// JavaScript's <c>encodeURIComponent</c>: letters, digits and
    /// <c>-_.!~*'()</c> as they are, everything else as the upper-case
    /// percent hex of its UTF-8 bytes.
    /// </summary>
    public static string EncodeUriComponent(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var encoded = new StringBuilder(text.Length);
        Span<byte> bytes = stackalloc byte[4];
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.IsAscii && (char.IsAsciiLetterOrDigit((char)rune.Value)
                || (char)rune.Value is '-' or '_' or '.' or '!' or '~' or '*' or '\'' or '(' or ')'))
            {
                encoded.Append((char)rune.Value);
                continue;
            }

            var length = rune.EncodeToUtf8(bytes);
            foreach (var value in bytes[..length])
            {
                encoded.Append('%').Append(value.ToString("X2", CultureInfo.InvariantCulture));
            }
        }

        return encoded.ToString();
    }

    /// <summary>
    /// A page's relative address resolved against the address it came from,
    /// as a browser resolves it: the path by the usual rules, the query kept
    /// as the page wrote it except for the characters a browser
    /// percent-encodes in a query (space, quotes, angle brackets, controls and
    /// anything beyond ASCII, the last as UTF-8).
    /// </summary>
    public static string Resolve(string reference, string baseAddress)
    {
        ArgumentNullException.ThrowIfNull(reference);
        var at = reference.IndexOf('?', StringComparison.Ordinal);
        var path = at < 0 ? reference : reference[..at];
        var resolved = new Uri(new Uri(baseAddress, UriKind.Absolute), path).GetLeftPart(UriPartial.Path);
        return at < 0 ? resolved : resolved + EncodeQuery(reference[at..]);
    }

    private static string EncodeQuery(string query)
    {
        var encoded = new StringBuilder(query.Length);
        Span<byte> bytes = stackalloc byte[4];
        foreach (var rune in query.EnumerateRunes())
        {
            // Printable ASCII but for the double quote, angle brackets and single quote.
            if (rune.Value is > 0x20 and < 0x7F and not 0x22 and not 0x3C and not 0x3E and not 0x27)
            {
                encoded.Append((char)rune.Value);
                continue;
            }

            var length = rune.EncodeToUtf8(bytes);
            foreach (var value in bytes[..length])
            {
                encoded.Append('%').Append(value.ToString("X2", CultureInfo.InvariantCulture));
            }
        }

        return encoded.ToString();
    }
}
