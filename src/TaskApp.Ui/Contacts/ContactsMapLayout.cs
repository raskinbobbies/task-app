using System.Globalization;

namespace TaskApp.Ui.Contacts;

public enum MapNodeKind { Root, Group, Person, Ghost }

/// <summary>One card on the Contacts mindmap, already positioned.</summary>
public sealed class MapNode : Observable
{
    private bool _selected;

    public required MapNodeKind Kind { get; init; }
    public required string Title { get; init; }
    public string Subtitle { get; init; } = string.Empty;
    public string Detail { get; init; } = string.Empty;
    public string Memo { get; init; } = string.Empty;
    public ContactPageRow? Row { get; init; }
    public string Address { get; init; } = string.Empty;
    public double X { get; internal set; }
    public double Y { get; internal set; }
    public double Width { get; init; }
    public double Height { get; init; }
    public List<MapNode> Children { get; } = [];

    public bool IsGhost => Kind == MapNodeKind.Ghost;
    public bool IsSelectable => Kind is MapNodeKind.Person or MapNodeKind.Ghost;
    public bool HasActiveTasks => Row?.HasActiveTasks == true;
    public bool HasSubtitle => Subtitle.Length > 0;
    public bool HasDetail => Detail.Length > 0;
    public bool HasMemo => Memo.Length > 0;
    public double Priority => Row?.PriorityWeight ?? 1.0;
    public string Key => Row is { } row ? row.Id.ToString("N") : $"ghost:{Address.ToLowerInvariant()}";
    public string AutomationId => $"Contacts.Map.{Kind}.{(IsSelectable ? Key : Title)}";
    public string SpokenName => string.Join(", ", new[] { Title, Subtitle, Detail }.Where(s => s.Length > 0));
    public string TrackAutomationId => $"Contacts.Map.Track.{Key}";
    public string TrackName => $"Track {Title}";
    public bool IsSelected { get => _selected; internal set => Set(ref _selected, value); }
    internal void NotifyPriorityChanged() => Raise(nameof(Priority));
}

/// <summary>A connector between two cards, as path mini-language (a cubic Bezier).</summary>
public sealed record MapEdge(string Data, bool Dashed);

/// <summary>A padded visual container around one organization/team subtree on the Contacts map.</summary>
public sealed record MapSection(string Title, double X, double Y, double Width, double Height);

public sealed record ContactsMap(
    IReadOnlyList<MapNode> Nodes,
    IReadOnlyList<MapEdge> Edges,
    IReadOnlyList<MapSection> Sections,
    double Width,
    double Height)
{
    public static ContactsMap Empty { get; } = new([], [], [], 0, 0);
}

/// <summary>Deterministic top-to-bottom org chart: activity-sorted team/topic sections stacked in vertical bands, with managers and wrapped direct-report rows underneath.</summary>
public static class ContactsMapLayout
{
    public const string GhostSubtitle = "Manager in GAL · not tracked";
    private const double HorizontalGap = 20, VerticalGap = 40, WrappedRowGap = 24;
    private const double SectionPadding = 16, SectionGap = 32;
    private const double MaxRowWidth = 1080;
    private const int MaxDirectPeersPerRow = 4;
    private const double GroupWidth = 200, GroupHeight = 80;
    private const double PersonWidth = 224, GhostHeight = 96;

    /// <param name="rows">The people to draw, in display order.</param>
    /// <param name="trackedAddresses">Every saved contact's addresses, filtered out or not: these never become ghosts.</param>
    /// <param name="sort">Orders sections and the people inside each, as the list's Sort menu does.</param>
    public static ContactsMap Build(
        IReadOnlyList<ContactPageRow> rows, ContactGroupMode mode, IReadOnlySet<string> trackedAddresses,
        ContactSortMode sort = ContactSortMode.MostTasks)
    {
        if (rows.Count == 0) return ContactsMap.Empty;
        var team = mode != ContactGroupMode.Topic;
        var effectiveMode = team ? ContactGroupMode.TeamOrOrg : ContactGroupMode.Topic;
        var fallback = team ? "Other" : "Uncategorized";

        var reportOrgByManager = team
            ? ContactsPageViewModel.BuildReportOrgByManager(rows)
            : (IReadOnlyDictionary<string, (int Index, string OrgKey)>)new Dictionary<string, (int Index, string OrgKey)>(StringComparer.OrdinalIgnoreCase);

        var groups = ContactsPageViewModel.OrderGroups(
            rows.GroupBy(r => ContactsPageViewModel.GroupKey(r, reportOrgByManager, effectiveMode), StringComparer.CurrentCultureIgnoreCase)
                .Select(g => (Name: g.Key, Members: SortMembers(g, sort))),
            g => g.Name, g => g.Members, fallback, sort);

        var nodes = new List<MapNode>();
        var sections = new List<MapSection>();
        var totalWidth = 0.0;
        var bandY = 0.0;
        var bandWidth = 0.0;
        var bandHeight = 0.0;

        foreach (var (name, members) in groups)
        {
            var people = members.Count == 1 ? "1 person" : $"{members.Count} people";
            var groupNode = new MapNode
            {
                Kind = MapNodeKind.Group, Title = name, Width = GroupWidth, Height = GroupHeight, Subtitle = people,
                Detail = ContactPageRow.CountText(members.Sum(r => r.ActiveCount), members.Sum(r => r.WaitingCount)),
            };
            groupNode.Children.AddRange(team ? Reporting(members, trackedAddresses) : members.Select(Person));

            var subNodes = new List<MapNode>();
            var subWidth = Place(groupNode, 0, 0, subNodes);
            var subHeight = subNodes.Max(n => n.Y + n.Height);
            var sectionWidth = subWidth + 2 * SectionPadding;
            var sectionHeight = subHeight + 2 * SectionPadding;

            if (bandWidth > 0 && bandWidth + SectionGap + sectionWidth > MaxRowWidth)
            {
                bandY += bandHeight + SectionGap;
                bandWidth = 0;
                bandHeight = 0;
            }

            var sectionX = bandWidth > 0 ? bandWidth + SectionGap : 0;
            var sectionY = bandY;
            sections.Add(new MapSection(name, sectionX, sectionY, sectionWidth, sectionHeight));

            foreach (var n in subNodes)
            {
                n.X += sectionX + SectionPadding;
                n.Y += sectionY + SectionPadding;
                nodes.Add(n);
            }

            bandWidth = sectionX + sectionWidth;
            bandHeight = Math.Max(bandHeight, sectionHeight);
            totalWidth = Math.Max(totalWidth, bandWidth);
        }

        var edges = nodes.SelectMany(n => n.Children.Select(c => Connect(n, c))).ToList();
        return new ContactsMap(nodes, edges, sections, totalWidth, sections.Max(s => s.Y + s.Height));
    }

    private static List<ContactPageRow> SortMembers(IEnumerable<ContactPageRow> members, ContactSortMode sort) =>
        (sort switch
        {
            ContactSortMode.Priority => members
                .OrderByDescending(r => r.PriorityWeight)
                .ThenByDescending(r => r.ActiveCount + r.WaitingCount),
            ContactSortMode.MostTasks => members
                .OrderByDescending(r => r.ActiveCount + r.WaitingCount)
                .ThenByDescending(r => r.PriorityWeight),
            _ => members.OrderBy(r => 0),
        }).ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

    private static List<MapNode> Reporting(List<ContactPageRow> members, IReadOnlySet<string> tracked)
    {
        var nodes = members.ToDictionary(r => r, Person);
        var byAddress = ContactsPageViewModel.BuildAddressIndex(members);
        var parents = new Dictionary<MapNode, MapNode>();
        var ghosts = new Dictionary<string, MapNode>(StringComparer.OrdinalIgnoreCase);
        var top = new List<MapNode>();
        foreach (var row in members)
        {
            var node = nodes[row];
            var address = row.Org?.ManagerAddress;
            MapNode? parent = null;
            if (address is not null && byAddress.TryGetValue(address, out var manager) && manager != row)
                parent = nodes[manager];
            else if (address is not null && address.Contains('@') && !tracked.Contains(address))
            {
                if (!ghosts.TryGetValue(address, out parent))
                {
                    var ghostTitle = NameFromAddress(address);
                    parent = new MapNode
                    {
                        Kind = MapNodeKind.Ghost, Title = ghostTitle, Subtitle = GhostSubtitle, Address = address,
                        Width = PersonWidth, Height = GhostHeight + (ghostTitle.Length > 20 ? 18 : 0),
                    };
                    ghosts.Add(address, parent);
                    top.Add(parent);
                }
            }
            // A link that would close a manager cycle is left out, so that person starts a chain of their own.
            for (var up = parent; up is not null; up = parents.GetValueOrDefault(up))
                if (up == node) { parent = null; break; }
            if (parent is null) { top.Add(node); continue; }
            parents[node] = parent;
            parent.Children.Add(node);
        }
        return top;
    }

    private static MapNode Person(ContactPageRow row) => new()
    {
        Kind = MapNodeKind.Person, Row = row, Title = row.Name, Subtitle = row.Org?.JobTitle ?? string.Empty,
        Detail = row.TaskCountText, Memo = row.Memo, Width = PersonWidth,
        Height = PersonHeight(row.Name, row.Org?.JobTitle, row.HasMemo ? row.Memo : null),
    };

    // Card text wraps to at most two lines each (the view caps them with TextLines.Max="2" and an ellipsis). Line
    // heights carry headroom for Segoe UI at 125-150% scaling, where rounding makes each line a pixel or two taller.
    private const double CardChrome = 26, TitleLine = 21, CaptionLine = 18, MemoChrome = 10;

    internal static double PersonHeight(string name, string? jobTitle, string? memo) =>
        CardChrome
        + TitleLine * Lines(name, 20)
        + CaptionLine * Lines(jobTitle, 28)
        + CaptionLine // the task count line
        + (string.IsNullOrEmpty(memo) ? 0 : MemoChrome + CaptionLine * Lines(memo, 26));

    private static int Lines(string? text, int charsPerLine) =>
        string.IsNullOrEmpty(text) ? 0 : text.Length > charsPerLine ? 2 : 1;

    /// <summary>"dana.lee2@example.test" reads as "Dana Lee".</summary>
    public static string NameFromAddress(string address)
    {
        var local = address.Split('@')[0];
        var words = local.Split(['.', '_', '-', '+'], StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w.Trim("0123456789".ToCharArray())).Where(w => w.Length > 0)
            .Select(w => char.ToUpperInvariant(w[0]) + w[1..].ToLowerInvariant()).ToList();
        return words.Count > 0 ? string.Join(' ', words) : local;
    }

    private static MapEdge Connect(MapNode from, MapNode to)
    {
        var (x1, y1, x2, y2) = (from.X + from.Width / 2, from.Y + from.Height, to.X + to.Width / 2, to.Y);
        var midY = (y1 + y2) / 2;
        return new MapEdge(string.Create(CultureInfo.InvariantCulture, $"M {x1},{y1} C {x1},{midY} {x2},{midY} {x2},{y2}"), from.IsGhost);
    }

    /// <summary>Places a subtree with its left edge at <paramref name="left"/> and top edge at <paramref name="y"/>, returning its width.</summary>
    private static double Place(MapNode node, double left, double y, List<MapNode> nodes)
    {
        nodes.Add(node);
        node.Y = y;
        if (node.Children.Count == 0)
        {
            node.X = left;
            return node.Width;
        }
        var first = nodes.Count;
        var rowY = y + node.Height + VerticalGap;
        var maxRowWidth = 0.0;
        for (var start = 0; start < node.Children.Count; start += MaxDirectPeersPerRow)
        {
            var count = Math.Min(MaxDirectPeersPerRow, node.Children.Count - start);
            var rowFirst = nodes.Count;
            var rowUsed = 0.0;
            for (var i = 0; i < count; i++)
            {
                var childLeft = left + rowUsed + (i > 0 ? HorizontalGap : 0);
                var childWidth = Place(node.Children[start + i], childLeft, rowY, nodes);
                rowUsed += (i > 0 ? HorizontalGap : 0) + childWidth;
            }
            maxRowWidth = Math.Max(maxRowWidth, rowUsed);
            var rowBottom = rowY;
            for (var i = rowFirst; i < nodes.Count; i++)
                rowBottom = Math.Max(rowBottom, nodes[i].Y + nodes[i].Height);
            rowY = rowBottom + WrappedRowGap;
        }
        if (node.Width > maxRowWidth)
        {
            // A parent wider than its children: shift them right so both share a centre line.
            var shift = (node.Width - maxRowWidth) / 2;
            for (var i = first; i < nodes.Count; i++) nodes[i].X += shift;
            node.X = left;
        }
        else node.X = left + (maxRowWidth - node.Width) / 2;
        return Math.Max(node.Width, maxRowWidth);
    }
}
