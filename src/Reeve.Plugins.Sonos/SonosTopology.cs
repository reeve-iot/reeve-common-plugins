using System.Xml.Linq;

namespace Reeve.Plugins.Sonos;

internal sealed record SonosZoneMember(string Uid, string ZoneName, SonosAddress Address, bool Invisible);

internal sealed record SonosZoneGroup(string CoordinatorUid, IReadOnlyList<SonosZoneMember> Members)
{
    public SonosZoneMember? Coordinator => Members.FirstOrDefault(m => m.Uid == CoordinatorUid);

    public IReadOnlyList<SonosZoneMember> VisibleMembersCoordinatorFirst() =>
        Members.Where(m => !m.Invisible).OrderBy(m => m.Uid == CoordinatorUid ? 0 : 1).ToList();
}

internal sealed record SonosTopology(IReadOnlyList<SonosZoneGroup> Groups)
{
    public SonosZoneGroup? GroupOf(string uid) => Groups.FirstOrDefault(g => g.Members.Any(m => m.Uid == uid));

    public bool IsShared(Uri address) => Groups.SelectMany(g => g.Members).Count(m => m.Address.BaseUrl == address) > 1;

    public IEnumerable<SonosZoneMember> VisibleMembers => Groups.SelectMany(g => g.Members).Where(m => !m.Invisible);

    public static SonosTopology? TryParse(string? zoneGroupState)
    {
        if (SonosXml.TryParse(zoneGroupState) is not { } doc) return null;

        var groups = new List<SonosZoneGroup>();
        foreach (var group in doc.Descendants("ZoneGroup"))
        {
            var coordinator = (string?)group.Attribute("Coordinator");
            if (string.IsNullOrEmpty(coordinator)) continue;
            var members = group.Elements("ZoneGroupMember").Select(ParseMember).OfType<SonosZoneMember>().ToList();
            if (members.Count > 0) groups.Add(new SonosZoneGroup(coordinator, members));
        }
        return new SonosTopology(groups);
    }

    private static SonosZoneMember? ParseMember(XElement member)
    {
        var uid = (string?)member.Attribute("UUID");
        if (!SonosSpeakerDescription.IsUid(uid)) return null;
        var name = (string?)member.Attribute("ZoneName") ?? "";
        if (name.Length > SonosSpeakerDescription.MaxNameLength) name = name[..SonosSpeakerDescription.MaxNameLength];
        return new SonosZoneMember(uid, name, SonosAddress.FromDevice((string?)member.Attribute("Location")),
            (string?)member.Attribute("Invisible") == "1");
    }
}
