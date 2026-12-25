using System.Text.Json;
using DefenseClaw.Core.Gateway.Models;

namespace DefenseClaw.Tests;

/// <summary>The Emergency Stop part of <c>/health</c> (runtime 1.0.14, <see cref="EmergencyStopHealth"/>), as the gateway writes it. Synthetic JSON.</summary>
public sealed class EmergencyStopHealthTests
{
    private static GatewayHealth Health(string? block) =>
        JsonSerializer.Deserialize<GatewayHealth>(
            "{\"uptime_ms\":1000,\"api\":{\"state\":\"running\"}" + (block is null ? string.Empty : ",\"emergency_stop\":" + block) + "}",
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    [Fact]
    public void No_block_or_no_active_stop_says_nothing()
    {
        Assert.Null(Health(null).EmergencyStop);
        Assert.Null(Health("{\"state\":\"running\",\"details\":{\"active\":false,\"active_count\":0,\"epoch\":0}}").EmergencyStop);
    }

    [Fact]
    public void An_active_stop_carries_its_mode_and_count()
    {
        var stop = Health("{\"state\":\"running\",\"details\":{\"active\":true,\"active_count\":2,\"epoch\":7,\"mode\":\"halt\"}}").EmergencyStop;

        Assert.Equal(new EmergencyStopHealth(false, string.Empty, "halt", 2), stop);
    }

    [Fact]
    public void A_damaged_state_is_invalid_and_carries_the_reason()
    {
        var stop = Health("{\"state\":\"error\",\"last_error\":\"state.json: bad\",\"details\":{\"active\":true,\"invalid\":true,\"invalid_reason\":\"state.json: bad\",\"epoch\":3}}").EmergencyStop;

        Assert.Equal(new EmergencyStopHealth(true, "state.json: bad", string.Empty, 0), stop);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"on\"")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"details\":\"active\"}")]
    [InlineData("{\"details\":{\"active\":\"true\"}}")]
    public void A_block_of_the_wrong_shape_says_nothing_and_the_rest_still_reads(string block)
    {
        var health = Health(block);

        Assert.Null(health.EmergencyStop);
        Assert.Equal("running", health.Api!.State);
    }

    [Fact]
    public void Odd_values_beside_an_active_stop_do_not_hide_it_and_long_text_is_cut()
    {
        Assert.Equal(
            new EmergencyStopHealth(false, string.Empty, string.Empty, 0),
            Health("{\"details\":{\"active\":true,\"active_count\":\"many\",\"mode\":5}}").EmergencyStop);
        Assert.Equal(
            EmergencyStopHealth.MaxChars,
            Health("{\"details\":{\"invalid\":true,\"invalid_reason\":\"" + new string('x', 5000) + "\"}}").EmergencyStop!.Reason.Length);
    }
}
