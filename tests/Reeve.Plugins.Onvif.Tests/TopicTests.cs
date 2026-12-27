using System.Xml.Linq;
using AwesomeAssertions;
using Reeve.Plugins.Onvif.Camera;
using Reeve.Plugins.Onvif.Events;
using Xunit;

namespace Reeve.Plugins.Onvif.Tests;

public class TopicTests
{
    private static List<CameraReading> Read(
        string topic, string source, string data, string attributes = "PropertyOperation=\"Changed\"", string names = "")
    {
        var reply = XElement.Parse($"""
            <PullMessagesResponse xmlns:b="http://docs.oasis-open.org/wsn/b-2" xmlns:t="http://www.onvif.org/ver10/schema" xmlns:any="urn:vendor">
            <b:NotificationMessage><b:Topic Dialect="x" {names}>{topic}</b:Topic><b:Message><t:Message UtcTime="2026-01-01T00:00:00Z" {attributes}>
            <t:Source>{source}</t:Source><t:Data>{data}</t:Data></t:Message></b:Message></b:NotificationMessage></PullMessagesResponse>
            """);
        return [.. EventMessages.Read(reply, VideoSources.Of([], null))];
    }

    private static string Item(string name, string value) => $"<t:SimpleItem Name=\"{name}\" Value=\"{value}\"/>";

    [Theory]
    [InlineData("tns1:RuleEngine/CellMotionDetector/Motion", "IsMotion", "true", CameraSignal.Motion, true)]
    [InlineData("tt:RuleEngine/CellMotionDetector/Motion", "IsMotion", "0", CameraSignal.Motion, false)]
    [InlineData("tns1:RuleEngine/tns1:CellMotionDetector/tns1:Motion", "IsMotion", "1", CameraSignal.Motion, true)]
    [InlineData(" tns1:VideoSource/MotionAlarm ", "State", "TRUE", CameraSignal.Motion, true)]
    [InlineData("RuleEngine/MotionRegionDetector/Motion", "State", "1", CameraSignal.Motion, true)]
    [InlineData("tns1:RuleEngine/tnsajax:MotionDetector/Detection", "Detected", "true", CameraSignal.Motion, true)]
    [InlineData("tns1:RuleEngine/FieldDetector/ObjectsInside", "IsInside", "false", CameraSignal.Motion, false)]
    [InlineData("tns1:VideoSource/GlobalSceneChange/ImagingService", "State", "true", CameraSignal.Tamper, true)]
    [InlineData("tns1:RuleEngine/CellMotionDetector/People", "IsPeople", "true", CameraSignal.Person, true)]
    [InlineData("tns1:RuleEngine/TPSmartEventDetector/TPSmartEvent", "IsVehicle", "true", CameraSignal.Vehicle, true)]
    [InlineData("tns1:RuleEngine/MyRuleDetector/DogCatDetect", "State", "true", CameraSignal.Animal, true)]
    [InlineData("tns1:RuleEngine/MyRuleDetector/Visitor", "State", "true", CameraSignal.Doorbell, true)]
    [InlineData("tns1:UserAlarm/IVA/HumanShapeDetect", "State", "true", CameraSignal.Person, true)]
    [InlineData("tns1:Device/Trigger/Relay", "LogicalState", "active", CameraSignal.Relay, true)]
    [InlineData("tns1:Device/Trigger/Relay", "LogicalState", "inactive", CameraSignal.Relay, false)]
    [InlineData("tns1:Device/Trigger/DigitalInput", "LogicalState", "maybe", CameraSignal.DigitalInput, null)]
    [InlineData("tns1:RuleEngine/CellMotionDetector/Motion", "Unheard", "7", CameraSignal.Motion, null)]
    internal void A_topic_reads_the_same_whatever_prefix_and_spelling_the_vendor_uses(
        string topic, string item, string value, CameraSignal signal, bool? active)
    {
        var reading = Read(topic, Item("Source", "0"), Item(item, value)).Should().ContainSingle().Subject;

        (reading.Signal, reading.Active).Should().Be((signal, active));
    }

    [Theory]
    [InlineData("tns1:Monitoring/ProcessorUsage")]
    [InlineData("tns1:RuleEngine/CellMotionDetector")]
    [InlineData("")]
    public void An_unknown_topic_says_nothing(string topic) =>
        Read(topic, "", Item("State", "true")).Should().BeEmpty();

    [Fact]
    public void A_list_of_object_classes_says_which_are_there_and_which_are_not()
    {
        var readings = Read("tns1:RuleEngine/ObjectDetection/Object", Item("VideoSourceToken", "0"), Item("ClassTypes", "Human Animal Unicorn"));

        readings.ToDictionary(r => r.Signal, r => r.Active).Should().BeEquivalentTo(new Dictionary<CameraSignal, bool?>
        {
            [CameraSignal.Person] = true, [CameraSignal.Animal] = true, [CameraSignal.Vehicle] = false, [CameraSignal.Face] = false,
        });
    }

    [Fact]
    public void An_object_id_of_a_crossing_is_not_a_state()
    {
        var reading = Read("tns1:RuleEngine/LineDetector/Crossed", Item("Rule", "Gate"), Item("ObjectId", "1")).Should().ContainSingle().Subject;

        (reading.Active, reading.Rule).Should().Be((null, "Gate"));
    }

    [Fact]
    public void The_topics_a_camera_lists_say_what_it_can_report()
    {
        var properties = XElement.Parse("""
            <r xmlns:tns1="http://www.onvif.org/ver10/topics" xmlns:w="http://docs.oasis-open.org/wsn/t-1" xmlns:t="http://www.onvif.org/ver10/schema"><w:TopicSet>
            <tns1:RuleEngine w:topic="true"><CellMotionDetector w:topic="true"><Motion w:topic="true"/><TpSmartEvent w:topic="true"><t:MessageDescription><t:Data>
            <t:SimpleItemDescription Name="IsPeople" Type="xs:boolean"/></t:Data></t:MessageDescription></TpSmartEvent></CellMotionDetector></tns1:RuleEngine>
            <tns1:Monitoring><ProcessorUsage w:topic="true"/></tns1:Monitoring></w:TopicSet></r>
            """);

        EventMessages.Announced(properties).Should().BeEquivalentTo([CameraSignal.Motion, CameraSignal.Person]);
    }

    [Fact]
    public void Motion_is_seen_while_any_rule_sees_it_and_gone_when_none_does()
    {
        var board = new SignalBoard();
        void Say(string rule, bool on, PropertyOperation operation = PropertyOperation.Changed) =>
            board.Apply(new CameraReading(CameraSignal.Motion, rule, on, operation, null, rule), DateTimeOffset.UnixEpoch);

        board.State(CameraSignal.Motion).Should().BeNull();
        Say("a", false);
        Say("b", true);
        board.State(CameraSignal.Motion).Should().BeTrue();
        Say("b", false);
        board.State(CameraSignal.Motion).Should().BeFalse();
        Say("a", false, PropertyOperation.Deleted);
        Say("b", false, PropertyOperation.Deleted);
        board.State(CameraSignal.Motion).Should().BeNull();
    }

    [Fact]
    public void A_camera_that_invents_ever_new_sources_cannot_fill_the_memory()
    {
        var board = new SignalBoard();
        for (var i = 0; i < 5000; i++)
        {
            board.Apply(new CameraReading(CameraSignal.DigitalInput, $"{i}", false, PropertyOperation.Changed, $"{i}", null), DateTimeOffset.UnixEpoch);
        }

        board.IsFull.Should().BeTrue();
        board.Inputs.Count.Should().BeLessThan(100);
    }
}
