package com.decimaltech.lookit.lookit

import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import java.security.KeyPairGenerator
import java.security.KeyStore
import java.security.PrivateKey
import java.security.Signature
import java.security.interfaces.ECPublicKey
import java.security.spec.ECGenParameterSpec

/** The device identity key. It lives in the Android Keystore and never leaves it. */
object LookitKeystore {
    private const val ALIAS = "lookit_device_v3"

    @Synchronized
    private fun store(): KeyStore = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }

    @Synchronized
    private fun ensure(): KeyStore {
        val ks = store()
        if (!ks.containsAlias(ALIAS)) {
            val gen = KeyPairGenerator.getInstance(KeyProperties.KEY_ALGORITHM_EC, "AndroidKeyStore")
            gen.initialize(
                KeyGenParameterSpec.Builder(ALIAS, KeyProperties.PURPOSE_SIGN)
                    .setAlgorithmParameterSpec(ECGenParameterSpec("secp256r1"))
                    .setDigests(KeyProperties.DIGEST_SHA256)
                    .setUserAuthenticationRequired(false)
                    .build()
            )
            gen.generateKeyPair()
        }
        return ks
    }

    fun publicKey(): ByteArray {
        val cert = ensure().getCertificate(ALIAS)
        return LookitCrypto.encodePublic(cert.publicKey as ECPublicKey)
    }

    /** Raw 64 byte r||s over SHA-256 of [message]. */
    fun sign(message: ByteArray): ByteArray {
        val key = ensure().getKey(ALIAS, null) as PrivateKey
        val sig = Signature.getInstance("SHA256withECDSA")
        sig.initSign(key)
        sig.update(message)
        return LookitCrypto.derToP1363(sig.sign())
    }
}
