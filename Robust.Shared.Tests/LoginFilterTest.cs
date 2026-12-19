/*
 * LuaCorp - This file is licensed under AGPLv3
 * Copyright (c) 2026 LuaCorp Contributors
 * See AGPLv3.txt for details.
 */

// LuaM
using System.Net;
using NUnit.Framework;
using Robust.Shared.Network;

namespace Robust.Shared.Tests;

[TestFixture]
public sealed class LoginFilterTest
{
    [Test]
    public void FilterIsOptionalAndPreservesStructuredDenial()
    {
        var net = new NetManager();
        var name = "Player";
        Assert.That(net.CheckLogin(IPAddress.Loopback, ref name, out var verify), Is.Null);
        Assert.That(verify, Is.Null);
        net.FilterLogin = (IPAddress ip, ref string user, out NetManager.IdentityFilter? check) =>
        {
            check = null;
            return new NetDenyReason("Check", new() { ["test"] = 3 });
        };
        var result = new NetConnectFailArgs(net.CheckLogin(IPAddress.Loopback, ref name, out _)!);
        Assert.That(result.Message.Int32Of("test"), Is.EqualTo(3));
        net.FilterLogin = (IPAddress ip, ref string user, out NetManager.IdentityFilter? check) =>
        {
            user = "Original";
            check = (_, type) => type == LoginType.LoggedIn ? null : new NetDenyReason("Guest");
            return null;
        };
        Assert.That(net.CheckLogin(IPAddress.Loopback, ref name, out verify), Is.Null);
        Assert.That(name, Is.EqualTo("Original"));
        var data = new NetUserData(default, name);
        Assert.That(verify!(data, LoginType.Guest)?.Text, Is.EqualTo("Guest"));
        Assert.That(verify(data, LoginType.LoggedIn), Is.Null);
    }
}