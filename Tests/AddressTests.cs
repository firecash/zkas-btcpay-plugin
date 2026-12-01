using BTCPayServer.Plugins.Zkas.Services;
using Xunit;

namespace BTCPayServer.Plugins.Zkas.Tests;

/// <summary>
/// Vectors written by the node's own encoder (`kaspa-addresses`, via the gateway's crate): the
/// first two shielded addresses of the viewing key for seed [7; 32], on several networks.
/// </summary>
public class AddressTests
{
    const string Main1 = "zkas:pymlrs05ey3wewv08nedheh39aj6w07fxvt2rs9dfg363gaekn4dhdmg0dhgy9saqvtf30cr8q9u2py";
    const string Main2 = "zkas:p8tpggynu38udzscz7khxgjpx62pycm2wftpc8jffu0yrt8cwrwjumdxdy4ds7xvr8ave0qa4ntaq5l";
    const string Dev1 = "zkasdev:pymlrs05ey3wewv08nedheh39aj6w07fxvt2rs9dfg363gaekn4dhdmg0dhgy9saqvtf30cuxvlhs5r";
    const string Test1 = "zkastest:pymlrs05ey3wewv08nedheh39aj6w07fxvt2rs9dfg363gaekn4dhdmg0dhgy9saqvtf30cw7h22ucp";
    const string TransparentMain = "zkas:qqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq7fwd2pgv";

    [Fact]
    public void Node_written_shielded_addresses_verify_on_their_own_network()
    {
        Assert.True(ZkasAddress.IsShieldedAddress(Main1, "zkas"));
        Assert.True(ZkasAddress.IsShieldedAddress(Main2, "zkas"));
        Assert.True(ZkasAddress.IsShieldedAddress(Dev1, "zkasdev"));
        Assert.True(ZkasAddress.IsShieldedAddress(Test1, "zkastest"));
    }

    [Fact]
    public void An_address_for_another_network_is_refused()
    {
        Assert.False(ZkasAddress.IsShieldedAddress(Dev1, "zkas"));
        Assert.False(ZkasAddress.IsShieldedAddress(Main1, "zkasdev"));
        // Same payload and checksum, prefix swapped: the checksum covers the prefix.
        Assert.False(ZkasAddress.IsShieldedAddress("zkas:" + Dev1.Split(':')[1], "zkas"));
    }

    [Fact]
    public void A_transparent_address_is_refused_even_with_a_valid_checksum()
    {
        Assert.False(ZkasAddress.IsShieldedAddress(TransparentMain, "zkas"));
    }

    [Fact]
    public void Any_single_changed_character_is_refused()
    {
        var body = Main1.Split(':')[1];
        const string charset = "qpzry9x8gf2tvdw0s3jn54khce6mua7l";
        for (var i = 0; i < body.Length; i++)
        {
            var replacement = charset[(charset.IndexOf(body[i]) + 1) % charset.Length];
            var mutated = "zkas:" + body[..i] + replacement + body[(i + 1)..];
            Assert.False(ZkasAddress.IsShieldedAddress(mutated, "zkas"), $"position {i}");
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("zkas:")]
    [InlineData("zkas")]
    [InlineData("ZKAS:PYMLRS05EY3WEWV08NEDHEH39AJ6W07FXVT2RS9DFG363GAEKN4DHDMG0DHGY9SAQVTF30CR8Q9U2PY")]
    [InlineData("zkas:pymlrs05ey3wewv08nedheh39aj6w07fxvt2rs9dfg363gaekn4dhdmg0dhgy9saqvtf30cr8q9u2pb")]
    [InlineData("zkas:pymlrs05ey3wewv08nedheh39aj6w07fxvt2rs9dfg363gaekn4dhdmg0dhgy9saqvtf30cr8q9u2p")]
    [InlineData("zkas:bymlrs05ey3wewv08nedheh39aj6w07fxvt2rs9dfg363gaekn4dhdmg0dhgy9saqvtf30cr8q9u2py")]
    public void Malformed_input_is_refused(string? address)
    {
        Assert.False(ZkasAddress.IsShieldedAddress(address, "zkas"));
    }
}
