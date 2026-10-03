using Sts2DevBridge.Core;

namespace Sts2DevMcp.Tests.Bridge;

/// <summary>argument rules shared by the server tool and the bridge route.</summary>
public class RunActionRequestTests
{
    [Theory]
    [InlineData("select_character", "IRONCLAD", null, RunAction.SelectCharacter)]
    [InlineData("ready", null, null, RunAction.Ready)]
    [InlineData("start_run", null, null, RunAction.StartRun)]
    [InlineData("start_run", "SILENT", "ABC123", RunAction.StartRun)]
    [InlineData("abandon_run", null, null, RunAction.AbandonRun)]
    [InlineData("quit", null, null, RunAction.Quit)]
    public void TryCreate_accepts_valid_combinations(string action, string? character, string? seed, RunAction expected)
    {
        Assert.True(RunActionRequest.TryCreate(action, character, seed, out var req, out var err), err);
        Assert.Equal(expected, req!.Action);
        Assert.Equal(character, req.Character);
        Assert.Equal(seed, req.Seed);
    }

    [Theory]
    [InlineData("", null, null, "action")]
    [InlineData("SELECT_CHARACTER", "IRONCLAD", null, "action")]
    [InlineData("embark", null, null, "action")]
    [InlineData("select_character", null, null, "character")]
    [InlineData("select_character", "ironclad", null, "character")]
    [InlineData("select_character", "IRON CLAD", null, "character")]
    [InlineData("select_character", "IRON\"CLAD", null, "character")]
    [InlineData("select_character", "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456", null, "character")]
    [InlineData("select_character", "IRONCLAD", "ABC", "seed")]
    [InlineData("ready", "IRONCLAD", null, "character")]
    [InlineData("ready", null, "ABC", "seed")]
    [InlineData("abandon_run", "IRONCLAD", null, "character")]
    [InlineData("quit", "IRONCLAD", null, "character")]
    [InlineData("quit", null, "ABC", "seed")]
    [InlineData("start_run", null, "", "seed")]
    [InlineData("start_run", null, "ABCDEFGHIJKLMNOPQRSTU", "seed")]
    [InlineData("start_run", null, "AB-12", "seed")]
    public void TryCreate_rejects_with_the_offending_field(string action, string? character, string? seed, string field)
    {
        Assert.False(RunActionRequest.TryCreate(action, character, seed, out _, out var err));
        Assert.Contains(field, err);
    }

    [Fact]
    public void Json_round_trips()
    {
        Assert.True(RunActionRequest.TryCreate("start_run", "DEFECT", "SEED42", out var req, out _));
        var json = req!.ToJson().ToJsonString();
        Assert.Equal("{\"action\":\"start_run\",\"character\":\"DEFECT\",\"seed\":\"SEED42\"}", json);
        Assert.True(RunActionRequest.TryParseJson(json, out var back, out var err), err);
        Assert.Equal(req, back);
    }

    [Fact]
    public void Json_omits_absent_values_and_accepts_nulls()
    {
        Assert.True(RunActionRequest.TryCreate("ready", null, null, out var req, out _));
        Assert.Equal("{\"action\":\"ready\"}", req!.ToJson().ToJsonString());
        Assert.True(RunActionRequest.TryParseJson("{\"action\":\"ready\",\"character\":null}", out _, out var err), err);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("\"ready\"")]
    [InlineData("{}")]
    [InlineData("{\"action\":\"ready\",\"action\":\"ready\"}")]
    [InlineData("{\"action\":\"ready\",\"extra\":1}")]
    [InlineData("{\"action\":1}")]
    [InlineData("{\"action\":\"select_character\",\"character\":[\"IRONCLAD\"]}")]
    public void TryParseJson_rejects_malformed_bodies(string body)
    {
        Assert.False(RunActionRequest.TryParseJson(body, out _, out var err));
        Assert.False(string.IsNullOrEmpty(err));
    }

    [Fact]
    public void TryParseJson_caps_length()
    {
        var body = "{\"action\":\"ready\",\"pad\":\"" + new string('x', RunActionRequest.MaxBodyLength) + "\"}";
        Assert.False(RunActionRequest.TryParseJson(body, out _, out var err));
        Assert.Contains("long", err);
    }

    [Theory]
    [InlineData(RunAction.SelectCharacter, "select_character")]
    [InlineData(RunAction.Ready, "ready")]
    [InlineData(RunAction.StartRun, "start_run")]
    [InlineData(RunAction.AbandonRun, "abandon_run")]
    [InlineData(RunAction.Quit, "quit")]
    public void Wire_names_are_snake_case(RunAction action, string wire)
    {
        Assert.Equal(wire, RunActionRequest.Wire(action));
    }
}
