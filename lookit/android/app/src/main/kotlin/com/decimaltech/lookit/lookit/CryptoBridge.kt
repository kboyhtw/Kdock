package com.decimaltech.lookit.lookit

import io.flutter.plugin.common.BinaryMessenger
import io.flutter.plugin.common.MethodCall
import io.flutter.plugin.common.MethodChannel

/**
 * Channel "lookit/crypto". It runs on its own background thread (one queue), so signing,
 * key creation and AES never touch the main thread and calls are handled in the order sent.
 */
object CryptoBridge {
    private val crypto = LookitCrypto()

    fun bind(messenger: BinaryMessenger) {
        val queue = messenger.makeBackgroundTaskQueue()
        MethodChannel(messenger, "lookit/crypto", io.flutter.plugin.common.StandardMethodCodec.INSTANCE, queue)
            .setMethodCallHandler { call, result ->
                try {
                    result.success(handle(call))
                } catch (ex: Exception) {
                    result.error("crypto", ex.javaClass.simpleName, null)
                }
            }
    }

    private fun bytes(call: MethodCall, name: String): ByteArray = call.argument<ByteArray>(name)!!
    private fun int(call: MethodCall, name: String): Int = call.argument<Int>(name)!!

    private fun handle(call: MethodCall): Any? = when (call.method) {
        "identity" -> LookitKeystore.publicKey()
        "sign" -> LookitKeystore.sign(bytes(call, "m"))
        "random" -> crypto.random(int(call, "n"))
        "ephemeral" -> crypto.newEphemeral().let { mapOf("h" to it.first, "pub" to it.second) }
        "agree" -> crypto.agree(int(call, "h"), bytes(call, "pub"))
        "verify" -> crypto.verify(bytes(call, "pub"), bytes(call, "m"), bytes(call, "sig"))
        "key" -> crypto.newKey(bytes(call, "k"))
        "seal" -> crypto.seal(int(call, "h"), bytes(call, "n"), bytes(call, "d"), int(call, "head"))
        "open" -> crypto.open(int(call, "h"), bytes(call, "n"), bytes(call, "d"))
        "release" -> {
            crypto.release(int(call, "h"))
            crypto.forget(int(call, "h"))
            null
        }
        else -> throw IllegalArgumentException("unknown")
    }
}
