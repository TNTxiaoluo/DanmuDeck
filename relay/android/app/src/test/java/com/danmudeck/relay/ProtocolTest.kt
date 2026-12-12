package com.danmudeck.relay

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

// Same vectors as tools/Test-RelayProtocol.ps1 (console side).
class ProtocolTest {
    private val code = "123456"
    private val nonceR = "00112233445566778899aabbccddeeff"
    private val nonceD = "ffeeddccbbaa99887766554433221100"

    @Test fun pairingVectors() {
        assertEquals("2d7f0414b5107a9980fdc157b9c65095f4d1bd32e4f066e62b7a512157ab1fbb", Protocol.pairProof(code, nonceR, nonceD))
        val key = Protocol.pairKey(code, nonceR, nonceD)
        assertEquals("54821b4db3a6d0547a3dcfa6f970717ab273d5d4ec6c03b6ba8e5bba6b6244fd", Protocol.hex(key))
        assertEquals("c693208962bea85feaa2895c304ac20828799eaf673d2bc0ae57a4cd671aba50", Protocol.relayMac(key, nonceD, nonceR))
        assertEquals("90bd5971d94e19691540f23d913cf59d45221021cc7a712c823ff26d7f552ab7", Protocol.deviceMac(key, nonceR, nonceD))
    }

    @Test fun compare() {
        assertTrue(Protocol.same("abc", "abc"))
        assertFalse(Protocol.same("abc", "abd"))
        assertFalse(Protocol.same("abc", null))
        assertEquals(32, Protocol.nonce().length)
    }

    @Test fun notifyHeaders() {
        val text = Protocol.notify("id1", "Pixel\r\n8", 9959, "windows", true)
        assertTrue(text.startsWith("NOTIFY * HTTP/1.1\r\n"))
        assertTrue(text.contains("\r\nNT: urn:danmudeck:relay:1\r\n"))
        assertTrue(text.contains("\r\nX-DD-NAME: Pixel  8\r\n"))
        assertTrue(text.contains("\r\nX-DD-TARGET: windows\r\nX-DD-PAIRING: 1\r\n"))
    }

    @Test fun shareLinks() {
        assertEquals("BV1xx411c7mD", (ShareLink.parse("【标题】 https://www.bilibili.com/video/BV1xx411c7mD?p=1") as ShareLink.Result.Play).params.getString("bvid"))
        assertEquals(170001L, (ShareLink.parse("https://www.bilibili.com/video/av170001/") as ShareLink.Result.Play).params.getLong("aid"))
        assertEquals(800211L, (ShareLink.parse("https://www.bilibili.com/bangumi/play/ep800211") as ShareLink.Result.Play).params.getLong("epId"))
        assertEquals(21452505L, (ShareLink.parse("https://live.bilibili.com/21452505?x=1") as ShareLink.Result.Play).params.getLong("roomId"))
        assertTrue(ShareLink.parse("https://www.bilibili.com/bangumi/play/ss12548") is ShareLink.Result.Unsupported)
        assertTrue(ShareLink.parse("hello") is ShareLink.Result.NotFound)
    }
}
