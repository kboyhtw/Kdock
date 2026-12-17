package com.decimaltech.lookit.lookit

import java.math.BigInteger
import java.security.AlgorithmParameters
import java.security.KeyFactory
import java.security.KeyPairGenerator
import java.security.PrivateKey
import java.security.PublicKey
import java.security.SecureRandom
import java.security.Signature
import java.security.interfaces.ECPrivateKey
import java.security.interfaces.ECPublicKey
import java.security.spec.ECGenParameterSpec
import java.security.spec.ECParameterSpec
import java.security.spec.ECPoint
import java.security.spec.ECPrivateKeySpec
import java.security.spec.ECPublicKeySpec
import java.security.spec.InvalidKeySpecException
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.atomic.AtomicInteger
import javax.crypto.Cipher
import javax.crypto.KeyAgreement
import javax.crypto.Mac
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec

/**
 * Lookit protocol 3 crypto. No Android classes here, so plain JVM unit tests can run it
 * against the shared known answers. Data encryption (AES-GCM) uses the platform provider,
 * which is hardware accelerated on phones.
 */
class LookitCrypto {
    private val random = SecureRandom()
    private val handles = AtomicInteger(1)
    private val ephemerals = ConcurrentHashMap<Int, PrivateKey>()
    private val keys = ConcurrentHashMap<Int, SecretKeySpec>()

    fun random(length: Int): ByteArray = ByteArray(length).also { random.nextBytes(it) }

    /** Returns the handle and the 65 byte public key. */
    fun newEphemeral(): Pair<Int, ByteArray> {
        val gen = KeyPairGenerator.getInstance("EC")
        gen.initialize(ECGenParameterSpec("secp256r1"), random)
        val pair = gen.generateKeyPair()
        val handle = handles.getAndIncrement()
        ephemerals[handle] = pair.private
        return handle to encodePublic(pair.public as ECPublicKey)
    }

    /** Tests: an ephemeral key from a fixed private scalar. */
    fun ephemeralFromScalar(scalar: ByteArray): Pair<Int, ByteArray> {
        val spec = curve()
        val d = BigInteger(1, scalar)
        val kf = KeyFactory.getInstance("EC")
        val priv = kf.generatePrivate(ECPrivateKeySpec(d, spec))
        val handle = handles.getAndIncrement()
        ephemerals[handle] = priv
        return handle to publicForScalar(d)
    }

    fun publicForScalar(d: BigInteger): ByteArray {
        // multiply the generator by using a throwaway key pair is not possible, so use the
        // provider: derive the public point with ECDH against the generator is not allowed either.
        // The simple route is scalar multiplication on the affine curve.
        val spec = curve()
        val point = multiply(spec.generator, d, spec)
        return encodePoint(point)
    }

    fun agree(handle: Int, peerPublic: ByteArray): ByteArray {
        val own = ephemerals.remove(handle) ?: throw IllegalStateException("Unknown key")
        val peer = decodePublic(peerPublic)
        val agreement = KeyAgreement.getInstance("ECDH")
        agreement.init(own)
        agreement.doPhase(peer, true)
        val z = agreement.generateSecret()
        return if (z.size == 32) z else toFixed(BigInteger(1, z), 32)
    }

    fun forget(handle: Int) {
        ephemerals.remove(handle)
    }

    fun newKey(raw: ByteArray): Int {
        require(raw.size == 32) { "Key must be 32 bytes" }
        val handle = handles.getAndIncrement()
        keys[handle] = SecretKeySpec(raw.copyOf(), "AES")
        return handle
    }

    fun release(handle: Int) {
        keys.remove(handle)
    }

    /** headroom zero bytes, then ciphertext and the 16 byte tag. */
    fun seal(handle: Int, nonce: ByteArray, plain: ByteArray, headroom: Int): ByteArray {
        val key = keys[handle] ?: throw IllegalStateException("Unknown key")
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.ENCRYPT_MODE, key, GCMParameterSpec(128, nonce))
        val out = ByteArray(headroom + plain.size + 16)
        val written = cipher.doFinal(plain, 0, plain.size, out, headroom)
        check(headroom + written == out.size)
        return out
    }

    /** The plain bytes, or null when the tag does not match. */
    fun open(handle: Int, nonce: ByteArray, sealed: ByteArray): ByteArray? {
        if (sealed.size < 16) return null
        val key = keys[handle] ?: return null
        return try {
            val cipher = Cipher.getInstance("AES/GCM/NoPadding")
            cipher.init(Cipher.DECRYPT_MODE, key, GCMParameterSpec(128, nonce))
            cipher.doFinal(sealed)
        } catch (_: Exception) {
            null
        }
    }

    fun verify(publicKey: ByteArray, message: ByteArray, signature: ByteArray): Boolean {
        if (signature.size != 64) return false
        return try {
            val sig = Signature.getInstance("SHA256withECDSA")
            sig.initVerify(decodePublic(publicKey))
            sig.update(message)
            sig.verify(p1363ToDer(signature))
        } catch (_: Exception) {
            false
        }
    }

    /** Signs with a software private scalar (tests). The device uses the Keystore instead. */
    fun signWithScalar(scalar: ByteArray, message: ByteArray): ByteArray {
        val priv = KeyFactory.getInstance("EC").generatePrivate(ECPrivateKeySpec(BigInteger(1, scalar), curve()))
        val sig = Signature.getInstance("SHA256withECDSA")
        sig.initSign(priv)
        sig.update(message)
        return derToP1363(sig.sign())
    }

    companion object {
        private val p = BigInteger("ffffffff00000001000000000000000000000000ffffffffffffffffffffffff", 16)

        fun curve(): ECParameterSpec {
            val params = AlgorithmParameters.getInstance("EC")
            params.init(ECGenParameterSpec("secp256r1"))
            return params.getParameterSpec(ECParameterSpec::class.java)
        }

        fun toFixed(value: BigInteger, size: Int): ByteArray {
            val raw = value.toByteArray()
            val out = ByteArray(size)
            val copy = minOf(raw.size, size)
            System.arraycopy(raw, raw.size - copy, out, size - copy, copy)
            return out
        }

        fun encodePoint(point: ECPoint): ByteArray {
            val out = ByteArray(65)
            out[0] = 4
            System.arraycopy(toFixed(point.affineX, 32), 0, out, 1, 32)
            System.arraycopy(toFixed(point.affineY, 32), 0, out, 33, 32)
            return out
        }

        fun encodePublic(key: ECPublicKey): ByteArray = encodePoint(key.w)

        /** Checks the point is on the curve; throws otherwise. */
        fun decodePublic(bytes: ByteArray): PublicKey {
            if (bytes.size != 65 || bytes[0].toInt() != 4) throw InvalidKeySpecException("Bad point")
            val x = BigInteger(1, bytes.copyOfRange(1, 33))
            val y = BigInteger(1, bytes.copyOfRange(33, 65))
            val spec = curve()
            if (x >= p || y >= p) throw InvalidKeySpecException("Bad point")
            val a = spec.curve.a
            val b = spec.curve.b
            if (y.multiply(y).mod(p) != x.pow(3).add(a.multiply(x)).add(b).mod(p)) {
                throw InvalidKeySpecException("Not on the curve")
            }
            return KeyFactory.getInstance("EC").generatePublic(ECPublicKeySpec(ECPoint(x, y), spec))
        }

        fun p1363ToDer(sig: ByteArray): ByteArray {
            fun part(raw: ByteArray): ByteArray {
                var v = BigInteger(1, raw).toByteArray() // keeps a sign byte when needed
                if (v.isEmpty()) v = byteArrayOf(0)
                return byteArrayOf(0x02, v.size.toByte()) + v
            }
            val r = part(sig.copyOfRange(0, 32))
            val s = part(sig.copyOfRange(32, 64))
            val body = r + s
            return byteArrayOf(0x30, body.size.toByte()) + body
        }

        fun derToP1363(der: ByteArray): ByteArray {
            var at = 0
            require(der[at++].toInt() == 0x30)
            var len = der[at++].toInt() and 0xff
            if (len and 0x80 != 0) {
                val count = len and 0x7f
                len = 0
                repeat(count) { len = (len shl 8) or (der[at++].toInt() and 0xff) }
            }
            fun readInt(): ByteArray {
                require(der[at++].toInt() == 0x02)
                val n = der[at++].toInt() and 0xff
                val v = der.copyOfRange(at, at + n)
                at += n
                return toFixed(BigInteger(1, v), 32)
            }
            val r = readInt()
            val s = readInt()
            return r + s
        }

        fun hmac(key: ByteArray, data: ByteArray): ByteArray {
            val mac = Mac.getInstance("HmacSHA256")
            mac.init(SecretKeySpec(key, "HmacSHA256"))
            return mac.doFinal(data)
        }

        fun hkdfExtract(salt: ByteArray, ikm: ByteArray): ByteArray = hmac(salt, ikm)

        fun hkdfExpand(prk: ByteArray, info: ByteArray, length: Int): ByteArray {
            val out = java.io.ByteArrayOutputStream()
            var previous = ByteArray(0)
            var counter = 1
            while (out.size() < length) {
                previous = hmac(prk, previous + info + byteArrayOf(counter.toByte()))
                out.write(previous)
                counter++
            }
            return out.toByteArray().copyOf(length)
        }

        // Plain affine scalar multiplication, only used by tests to derive public keys.
        private fun add(a: ECPoint?, b: ECPoint?, spec: ECParameterSpec): ECPoint? {
            if (a == null) return b
            if (b == null) return a
            val lambda: BigInteger
            if (a.affineX == b.affineX) {
                if ((a.affineY + b.affineY).mod(p) == BigInteger.ZERO) return null
                lambda = (a.affineX.pow(2).multiply(BigInteger.valueOf(3)).add(spec.curve.a))
                    .multiply(a.affineY.shiftLeft(1).modInverse(p)).mod(p)
            } else {
                lambda = (b.affineY - a.affineY).multiply((b.affineX - a.affineX).mod(p).modInverse(p)).mod(p)
            }
            val x = (lambda.pow(2) - a.affineX - b.affineX).mod(p)
            val y = (lambda.multiply(a.affineX - x) - a.affineY).mod(p)
            return ECPoint(x, y)
        }

        fun multiply(g: ECPoint, k: BigInteger, spec: ECParameterSpec): ECPoint {
            var result: ECPoint? = null
            var addend: ECPoint? = g
            var n = k
            while (n.signum() > 0) {
                if (n.testBit(0)) result = add(result, addend, spec)
                addend = add(addend, addend, spec)
                n = n.shiftRight(1)
            }
            return result!!
        }
    }
}
