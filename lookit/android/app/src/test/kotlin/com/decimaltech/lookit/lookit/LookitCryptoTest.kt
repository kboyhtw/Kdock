package com.decimaltech.lookit.lookit

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File
import java.math.BigInteger

/** Checks the Kotlin crypto against the known answers made by the C# side. */
class LookitCryptoTest {
    private val json: String = run {
        var dir: File? = File("").absoluteFile
        var found: File? = null
        while (dir != null && found == null) {
            val f = File(dir, "tests/vectors/v3.json")
            if (f.exists()) found = f
            dir = dir.parentFile
        }
        requireNotNull(found) { "tests/vectors/v3.json not found" }.readText()
    }

    private fun hex(s: String) = ByteArray(s.length / 2) { s.substring(it * 2, it * 2 + 2).toInt(16).toByte() }
    private fun hex(b: ByteArray) = b.joinToString("") { "%02x".format(it) }

    /** First value of "name" inside the object that starts after [section]. */
    private fun field(section: String, name: String): String {
        val start = if (section.isEmpty()) 0 else json.indexOf("\"$section\"")
        require(start >= 0) { section }
        val m = Regex("\"$name\":\\s*\"([0-9a-fA-F]+)\"").find(json, start)
        return requireNotNull(m) { "$section.$name" }.groupValues[1]
    }

    private fun sha256(b: ByteArray) = java.security.MessageDigest.getInstance("SHA-256").digest(b)

    @Test fun publicKeysFollowFromScalars() {
        val c = LookitCrypto()
        val pub = c.publicForScalar(BigInteger(1, hex(field("initiator", "identityPrivateKey"))))
        assertEquals(field("initiator", "identityPublicKey"), hex(pub))
        assertEquals(field("initiator", "fingerprint"), hex(sha256(pub)))
    }

    @Test fun keyScheduleMatches() {
        val c = LookitCrypto()
        val (h, pub) = c.ephemeralFromScalar(hex(field("initiator", "ephemeralPrivateKey")))
        assertEquals(field("initiator", "ephemeralPublicKey"), hex(pub))
        val z = c.agree(h, hex(field("responder", "ephemeralPublicKey")))
        assertEquals(field("", "Z"), hex(z))
        val t = hex(field("", "T"))
        val prk = LookitCrypto.hkdfExtract(t, z)
        assertEquals(field("", "PRK"), hex(prk))
        fun x(info: String, n: Int) = hex(LookitCrypto.hkdfExpand(prk, info.toByteArray(Charsets.US_ASCII), n))
        assertEquals(field("keys", "hsI2R"), x("lookit hs i2r", 32))
        assertEquals(field("keys", "hsR2I"), x("lookit hs r2i", 32))
        assertEquals(field("keys", "dataI2R"), x("lookit data i2r", 32))
        assertEquals(field("keys", "dataR2I"), x("lookit data r2i", 32))
        assertEquals(field("keys", "check8"), x("lookit check", 8))
    }

    @Test fun boxesOpenAndSignaturesVerify() {
        val c = LookitCrypto()
        val hsI2R = c.newKey(hex(field("keys", "hsI2R")))
        val plain = c.open(hsI2R, ByteArray(12), hex(field("boxInitiator", "box")))
        assertEquals(field("boxInitiator", "plaintext"), hex(plain!!))
        assertTrue(c.verify(hex(field("initiator", "identityPublicKey")),
            hex(field("boxInitiator", "signedMessage")), hex(field("boxInitiator", "signature"))))
        assertFalse(c.verify(hex(field("responder", "identityPublicKey")),
            hex(field("boxInitiator", "signedMessage")), hex(field("boxInitiator", "signature"))))
        // our own signature must verify too, in the raw form the other side expects
        val sig = c.signWithScalar(hex(field("initiator", "identityPrivateKey")), byteArrayOf(1, 2, 3))
        assertEquals(64, sig.size)
        assertTrue(c.verify(hex(field("initiator", "identityPublicKey")), byteArrayOf(1, 2, 3), sig))
    }

    @Test fun sealedFramesMatchBothWays() {
        val c = LookitCrypto()
        val keyA = c.newKey(hex(field("keys", "dataI2R")))
        val keyB = c.newKey(hex(field("keys", "dataR2I")))
        fun nonce(n: Int) = ByteArray(12).also { it[11] = n.toByte() }
        val a = listOf("framesInitiatorToResponder" to keyA, "framesResponderToInitiator" to keyB)
        for ((section, key) in a) {
            var from = json.indexOf("\"$section\"")
            for (i in 0..2) {
                val plain = hex(Regex("\"plainPayload\":\\s*\"([0-9a-f]+)\"").find(json, from)!!.groupValues[1])
                val sealedHex = Regex("\"sealedPayload\":\\s*\"([0-9a-f]+)\"").find(json, from)!!
                val sealed = c.seal(key, nonce(i), plain, 4)
                assertArrayEquals(ByteArray(4), sealed.copyOfRange(0, 4))
                assertEquals(sealedHex.groupValues[1], hex(sealed.copyOfRange(4, sealed.size)))
                assertArrayEquals(plain, c.open(key, nonce(i), sealed.copyOfRange(4, sealed.size)))
                val bad = sealed.copyOfRange(4, sealed.size).also { it[it.size - 1] = (it[it.size - 1].toInt() xor 1).toByte() }
                assertNull(c.open(key, nonce(i), bad))
                assertNull(c.open(key, nonce(i + 1), sealed.copyOfRange(4, sealed.size)))
                from = sealedHex.range.last
            }
        }
    }

    @Test fun pointOffTheCurveIsRefused() {
        val c = LookitCrypto()
        val (h, _) = c.newEphemeral()
        val bad = ByteArray(65).also { it[0] = 4; it[1] = 1 }
        try {
            c.agree(h, bad)
            throw AssertionError("should refuse")
        } catch (_: java.security.spec.InvalidKeySpecException) {
        }
    }

    @Test fun derAndRawSignaturesConvertBack() {
        val raw = ByteArray(64) { (it * 7 + 0x80).toByte() }
        raw[0] = 0; raw[32] = 0x81.toByte()
        assertArrayEquals(raw, LookitCrypto.derToP1363(LookitCrypto.p1363ToDer(raw)))
    }

    @Test fun speed() {
        val c = LookitCrypto()
        val key = c.newKey(ByteArray(32) { it.toByte() })
        val data = ByteArray(1 shl 20)
        val start = System.nanoTime()
        for (i in 0 until 200) {
            val s = c.seal(key, ByteArray(12).also { it[11] = (i and 0xff).toByte(); it[10] = (i shr 8).toByte() }, data, 4)
            assertEquals(data.size + 20, s.size)
        }
        val secs = (System.nanoTime() - start) / 1e9
        println("SPEED seal ${"%.0f".format(200 / secs)} MB/s on the JVM")
    }
}
