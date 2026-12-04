using System.Security.Cryptography;
using Aion.Protocol.Native;
using Xunit;

namespace Aion.Protocol.Tests;

/// <summary>Steam build 27137957: new login opcodes and field orders (client DevPacketData_GameServer_* reflection).</summary>
public sealed class Steam27137957WireTests
{
    [Fact]
    public void Greeting_0x4628_is_read_with_the_new_field_order()
    {
        using var rsa = RSA.Create(2048);
        var der = rsa.ExportRSAPublicKey();
        var body = PacketWriter.Opcode(0x4628)
            .U8(1).String("KR").U8(2).U8(0).U8(3).Bytes(der).U8(4).I32(27137957)
            .ToArray();

        Assert.True(NativeHandshake.IsWorldGreeting(body));
        var key = NativeHandshake.ReadWorldGreeting(body, out var v13, out var steam);
        Assert.True(v13);
        Assert.True(steam);
        var expected = rsa.ExportParameters(false);
        Assert.Equal(new System.Numerics.BigInteger(expected.Modulus, isUnsigned: true, isBigEndian: true), key.Modulus);
    }

    [Fact]
    public void Older_greetings_do_not_report_the_new_build()
    {
        using var rsa = RSA.Create(2048);
        var body = PacketWriter.Opcode(0x16FE)
            .U8(0).Bytes(rsa.ExportRSAPublicKey()).U8(0).U8(0).U8(0).U8(0).String("KR").I32(1)
            .ToArray();
        _ = NativeHandshake.ReadWorldGreeting(body, out var v13, out var steam);
        Assert.True(v13);
        Assert.False(steam);
    }

    [Fact]
    public void Reply_0xB2D2_puts_the_key_before_the_ping_threshold()
    {
        using var rsa = RSA.Create(2048);
        var p = rsa.ExportParameters(false);
        var key = new RsaPublicKey(
            new System.Numerics.BigInteger(p.Modulus, isUnsigned: true, isBigEndian: true),
            new System.Numerics.BigInteger(p.Exponent, isUnsigned: true, isBigEndian: true));
        var frame = NativeHandshake.WorldReply27137957(key, new byte[32]);
        _ = NativeVarint.Read(frame, 0, out var start);
        var reader = new PacketReader(frame[start..]);
        Assert.Equal(0xB2D2, reader.U16());
        Assert.Equal(0, reader.I32());      // server version
        Assert.Equal(0, reader.U16());      // result
        Assert.Equal(0, reader.I32());      // client version
        Assert.Equal(0, reader.I32());      // season offset
        Assert.Equal(256, reader.Bytes().Length);
        Assert.Equal(60000, reader.I32());  // ping threshold
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NpLogin_0xBC27_finds_the_account_session(bool separateReconnectByte)
    {
        const string account = "42:0f8fad5b-d9cb-469f-a165-70867728950e";
        var writer = PacketWriter.Opcode(0xBC27)
            .String("2nd").I64(0).String(account).U8(0).String("steam");
        if (separateReconnectByte) writer.U8(0);
        var body = writer.String("authn-ticket").ToArray();

        var identity = ClientIdentity.ParseWorld(body);
        Assert.Equal(account, identity.AccountSession);
        Assert.Equal("authn-ticket", identity.AuthnToken);
    }

    [Fact]
    public void Select_and_load_replies_use_the_new_opcodes_and_order()
    {
        WireContext.Steam27137957 = true;
        try
        {
            var select = GamePackets.SelectCharacterWorldV13(key: 7, dbId: 99, charKey: 5, customizingData: [1, 2], optionData: [3]);
            var reader = new PacketReader(select);
            Assert.Equal(0x90CA, reader.U16());
            Assert.Equal(7u, reader.Varint());
            Assert.Equal(0, reader.U16());
            Assert.Equal(new byte[] { 1, 2 }, reader.Bytes());
            Assert.Equal(99L, reader.I64());
            Assert.Equal(new byte[] { 3 }, reader.Bytes());
            Assert.Equal(0u, reader.Varint());
            Assert.Equal(0, reader.I32());
            Assert.Equal(5u, reader.Varint());
            Assert.Equal(0L, reader.I64());

            var load = GamePackets.ServerEnterMapPos(GamePackets.SpawnPosition, charKey: 5);
            Assert.Equal(0x36C8, load[0] | load[1] << 8);
        }
        finally
        {
            WireContext.Steam27137957 = false;
        }
        Assert.Equal(0x2053, GamePackets.SelectCharacterWorldV13(1, 1, 1)[0] | GamePackets.SelectCharacterWorldV13(1, 1, 1)[1] << 8);
    }
}
