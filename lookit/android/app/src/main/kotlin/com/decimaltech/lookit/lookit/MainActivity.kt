package com.decimaltech.lookit.lookit

import android.content.ContentValues
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.graphics.ImageFormat
import android.graphics.Rect
import android.graphics.YuvImage
import android.media.Image
import android.media.MediaCodec
import android.media.MediaFormat
import android.os.Build
import android.os.Environment
import android.os.Handler
import android.os.HandlerThread
import android.os.Looper
import android.os.SystemClock
import android.provider.MediaStore
import android.webkit.MimeTypeMap
import androidx.core.content.ContextCompat
import androidx.core.content.FileProvider
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.WindowInsetsControllerCompat
import io.flutter.embedding.android.FlutterActivity
import io.flutter.embedding.engine.FlutterEngine
import io.flutter.embedding.engine.dart.DartExecutor
import io.flutter.plugin.common.MethodChannel
import io.flutter.plugins.GeneratedPluginRegistrant
import java.io.ByteArrayOutputStream
import java.io.File
import java.nio.ByteBuffer
import java.util.concurrent.Executors

/**
 * One Flutter engine for the whole process. Leaving the screen destroys the activity but not
 * the engine, so Dart (and the desk links and copies it runs) keeps going in the background.
 */
object LookitEngine {
    private var engine: FlutterEngine? = null
    val decoder = H264Bridge()
    private val worker = Executors.newSingleThreadExecutor()
    private val main = Handler(Looper.getMainLooper())

    fun get(context: Context): FlutterEngine {
        engine?.let { return it }
        val app = context.applicationContext
        val created = FlutterEngine(app)
        GeneratedPluginRegistrant.registerWith(created)
        bind(created, app)
        created.dartExecutor.executeDartEntrypoint(DartExecutor.DartEntrypoint.createDefault())
        engine = created
        return created
    }

    private fun bind(engine: FlutterEngine, app: Context) {
        val messenger = engine.dartExecutor.binaryMessenger
        CryptoBridge.bind(messenger)
        StorageBridge.bind(messenger, app)
        MethodChannel(messenger, "lookit/h264").setMethodCallHandler { call, result ->
            if (call.method == "decode") {
                val bytes = call.arguments as? ByteArray
                if (bytes == null) result.success(null) else decoder.decode(bytes, result)
            } else {
                result.notImplemented()
            }
        }
        MethodChannel(messenger, "lookit/window").setMethodCallHandler { call, result ->
            val activity = MainActivity.current
            when (call.method) {
                "fill" -> {
                    activity?.fillDisplay()
                    result.success(null)
                }
                "immersive" -> {
                    activity?.immersive(call.arguments == true)
                    result.success(null)
                }
                else -> result.notImplemented()
            }
        }
        MethodChannel(messenger, "lookit/files").setMethodCallHandler { call, result ->
            val args = call.arguments as? Map<*, *>
            when (call.method) {
                "publish" -> {
                    val path = args?.get("path") as? String
                    val name = args?.get("name") as? String
                    if (path.isNullOrEmpty() || name.isNullOrEmpty()) {
                        result.success(null)
                    } else {
                        // copying a big file must not block the screen
                        worker.execute {
                            val published = try {
                                publishDownload(app, path, name)
                            } catch (_: Exception) {
                                null
                            }
                            main.post { result.success(published) }
                        }
                    }
                }
                "open" -> {
                    val path = args?.get("path") as? String
                    if (path.isNullOrEmpty()) {
                        result.success(null)
                    } else {
                        openLocal(app, path, args?.get("chooser") == true)
                        result.success(null)
                    }
                }
                else -> result.notImplemented()
            }
        }
        val keep = MethodChannel(messenger, "lookit/keep")
        KeepAliveBridge.channel = keep
        keep.setMethodCallHandler { call, result ->
            val args = call.arguments as? Map<*, *>
            when (call.method) {
                "show" -> {
                    MainActivity.current?.askNotificationsOnce()
                    val raw = args?.get("progress")
                    val fraction = when (raw) {
                        is Double -> raw
                        is Int -> raw.toDouble()
                        else -> -1.0
                    }
                    val percent = if (fraction < 0) -1 else (fraction * 100).toInt().coerceIn(0, 100)
                    val state = KeepState(
                        args?.get("title") as? String ?: "Lookit",
                        args?.get("text") as? String ?: "Connected",
                        args?.get("busy") == true,
                        args?.get("name") as? String,
                        percent,
                        args?.get("id") as? String,
                    )
                    show(app, state)
                    result.success(null)
                }
                "stop" -> {
                    KeepAliveService.wanted = false
                    val running = KeepAliveService.instance
                    if (running != null) running.shutdown()
                    result.success(null)
                }
                "moveToBack" -> {
                    MainActivity.current?.moveTaskToBack(true)
                    result.success(null)
                }
                else -> result.notImplemented()
            }
        }
    }

    private fun show(app: Context, state: KeepState) {
        KeepAliveService.wanted = true
        val running = KeepAliveService.instance
        if (running != null) {
            running.update(state)
            return
        }
        val intent = Intent(app, KeepAliveService::class.java)
            .putExtra(KeepAliveService.Title, state.title)
            .putExtra(KeepAliveService.Text, state.text)
            .putExtra(KeepAliveService.Busy, state.busy)
            .putExtra(KeepAliveService.Name, state.name)
            .putExtra(KeepAliveService.Progress, state.progress)
            .putExtra(KeepAliveService.CancelId, state.id)
        try {
            ContextCompat.startForegroundService(app, intent)
        } catch (_: Exception) {
            // Android 12 and later refuse to start a foreground service from the background
            // (ForegroundServiceStartNotAllowedException). The links go on; the next call from the
            // screen starts it.
        }
    }

    private fun openLocal(app: Context, path: String, chooser: Boolean) {
        val file = File(path)
        if (!file.exists()) return
        val uri = FileProvider.getUriForFile(app, "${app.packageName}.files", file)
        val mime = MimeTypeMap.getSingleton().getMimeTypeFromExtension(file.extension.lowercase()) ?: "*/*"
        val view = Intent(Intent.ACTION_VIEW).setDataAndType(uri, mime).addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
        val launch = if (chooser) Intent.createChooser(view, "Open with") else view
        launch.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        app.startActivity(launch)
    }

    private fun publishDownload(app: Context, srcPath: String, name: String): String {
        val src = File(srcPath)
        if (!src.exists()) return srcPath
        val resolver = app.contentResolver
        if (Build.VERSION.SDK_INT >= 29) {
            val values = ContentValues().apply {
                put(MediaStore.Downloads.DISPLAY_NAME, name)
                put(MediaStore.Downloads.MIME_TYPE, "application/octet-stream")
                put(MediaStore.Downloads.RELATIVE_PATH, Environment.DIRECTORY_DOWNLOADS + "/Lookit")
                put(MediaStore.Downloads.IS_PENDING, 1)
            }
            val uri = resolver.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, values)
                ?: return srcPath
            try {
                val out = resolver.openOutputStream(uri) ?: throw java.io.IOException("no output")
                out.use { stream -> src.inputStream().use { input -> input.copyTo(stream) } }
                values.clear()
                values.put(MediaStore.Downloads.IS_PENDING, 0)
                resolver.update(uri, values, null, null)
            } catch (ex: Exception) {
                // do not leave a half-written pending row behind
                try {
                    resolver.delete(uri, null, null)
                } catch (_: Exception) {
                }
                throw ex
            }
            // the system renames when the name was taken: report the name that was really used
            var shown = name
            try {
                resolver.query(uri, arrayOf(MediaStore.Downloads.DISPLAY_NAME), null, null, null)?.use { c ->
                    if (c.moveToFirst()) shown = c.getString(0) ?: name
                }
            } catch (_: Exception) {
            }
            return "Downloads/Lookit/$shown"
        }
        val dir = File(Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DOWNLOADS), "Lookit")
        dir.mkdirs()
        var target = File(dir, name)
        var n = 1
        while (target.exists()) {
            val base = name.substringBeforeLast('.', name)
            val ext = if (name.contains('.')) "." + name.substringAfterLast('.') else ""
            target = File(dir, "$base ($n)$ext")
            n++
        }
        src.copyTo(target, overwrite = false)
        return "Downloads/Lookit/${target.name}"
    }
}

class MainActivity : FlutterActivity() {
    private var lastFill = 0L

    override fun provideFlutterEngine(context: Context): FlutterEngine? = LookitEngine.get(context)

    // Closing the screen must not stop Dart: the links and copies live in the shared engine.
    override fun shouldDestroyEngineWithHost(): Boolean = false

    // The channels are bound once, in LookitEngine.
    override fun configureFlutterEngine(flutterEngine: FlutterEngine) {}

    override fun onCreate(savedInstanceState: android.os.Bundle?) {
        current = this
        super.onCreate(savedInstanceState)
    }

    override fun onResume() {
        super.onResume()
        current = this
        window.decorView.post { fillDisplay() }
    }

    fun askNotificationsOnce() {
        if (Build.VERSION.SDK_INT < 33) return
        if (ContextCompat.checkSelfPermission(this, android.Manifest.permission.POST_NOTIFICATIONS) == PackageManager.PERMISSION_GRANTED) return
        val prefs = getSharedPreferences("lookit_native", Context.MODE_PRIVATE)
        if (prefs.getBoolean("asked_notifications", false)) return
        prefs.edit().putBoolean("asked_notifications", true).apply()
        requestPermissions(arrayOf(android.Manifest.permission.POST_NOTIFICATIONS), 41)
    }

    /** Shows the normal storage permission dialog (Android 10 and older). False: it cannot be shown any more, so use the settings page. */
    fun askLegacyStorage(): Boolean {
        if (Build.VERSION.SDK_INT >= 30) return false
        val wanted = arrayOf(android.Manifest.permission.READ_EXTERNAL_STORAGE, android.Manifest.permission.WRITE_EXTERNAL_STORAGE)
        if (wanted.all { ContextCompat.checkSelfPermission(this, it) == PackageManager.PERMISSION_GRANTED }) return true
        val prefs = getSharedPreferences("lookit_native", Context.MODE_PRIVATE)
        val askedBefore = prefs.getBoolean("asked_storage", false)
        // asked before and the system will not show the dialog again: the person chose "Don't ask again"
        if (askedBefore && wanted.none { shouldShowRequestPermissionRationale(it) }) return false
        prefs.edit().putBoolean("asked_storage", true).apply()
        requestPermissions(wanted, 42)
        return true
    }

    fun fillDisplay() {
        if (Build.VERSION.SDK_INT < 34) return
        val now = SystemClock.uptimeMillis()
        if (now - lastFill < 1500) return
        lastFill = now
        window.decorView.post {
            try {
                requestFullscreenMode(FULLSCREEN_MODE_REQUEST_ENTER, null)
            } catch (_: Throwable) {
            }
        }
    }

    fun immersive(on: Boolean) {
        WindowCompat.setDecorFitsSystemWindows(window, !on)
        val controller = WindowInsetsControllerCompat(window, window.decorView)
        if (on) {
            controller.hide(WindowInsetsCompat.Type.systemBars())
            controller.systemBarsBehavior = WindowInsetsControllerCompat.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
        } else {
            controller.show(WindowInsetsCompat.Type.systemBars())
        }
    }

    override fun onDestroy() {
        if (current === this) current = null
        super.onDestroy()
    }

    companion object {
        @Volatile
        var current: MainActivity? = null
    }
}

/** Unpacks Lookit's H.264 packet and returns one JPEG frame. */
class H264Bridge {
    private val thread = HandlerThread("lookit-h264").also { it.start() }
    private val handler = Handler(thread.looper)
    private val main = Handler(android.os.Looper.getMainLooper())
    private var codec: MediaCodec? = null
    private var width = 0
    private var height = 0

    fun decode(packet: ByteArray, result: MethodChannel.Result) {
        handler.post {
            val jpeg = try {
                decodeOnThread(packet)
            } catch (_: Exception) {
                releaseCodec()
                null
            }
            main.post { result.success(jpeg) }
        }
    }

    fun release() {
        handler.post { releaseCodec() }
        thread.quitSafely()
    }

    private fun decodeOnThread(packet: ByteArray): ByteArray? {
        val unpacked = unpack(packet) ?: return null
        if (unpacked.key || codec == null || unpacked.width != width || unpacked.height != height) {
            if (!unpacked.key) return null
            open(unpacked)
        }
        val active = codec ?: return null
        val annex = toAnnexB(unpacked.header, unpacked.sample)
        val inIndex = active.dequeueInputBuffer(500_000)
        if (inIndex < 0) return null
        val input = active.getInputBuffer(inIndex) ?: return null
        input.clear()
        input.put(annex)
        active.queueInputBuffer(inIndex, 0, annex.size, 0, 0)
        val info = MediaCodec.BufferInfo()
        repeat(6) {
            val outIndex = active.dequeueOutputBuffer(info, 200_000)
            when {
                outIndex == MediaCodec.INFO_TRY_AGAIN_LATER -> return@repeat
                outIndex == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED -> return@repeat
                outIndex >= 0 -> {
                    val image = active.getOutputImage(outIndex)
                    val jpeg = if (image != null) imageToJpeg(image) else null
                    image?.close()
                    active.releaseOutputBuffer(outIndex, false)
                    if (jpeg != null) return jpeg
                }
            }
        }
        return null
    }

    private fun open(frame: Unpacked) {
        releaseCodec()
        val format = MediaFormat.createVideoFormat(MediaFormat.MIMETYPE_VIDEO_AVC, frame.width, frame.height)
        val csd = csd(frame.header)
        if (csd != null) format.setByteBuffer("csd-0", ByteBuffer.wrap(csd))
        val created = MediaCodec.createDecoderByType(MediaFormat.MIMETYPE_VIDEO_AVC)
        created.configure(format, null, null, 0)
        created.start()
        codec = created
        width = frame.width
        height = frame.height
    }

    private fun releaseCodec() {
        try {
            codec?.stop()
        } catch (_: Exception) {
        }
        try {
            codec?.release()
        } catch (_: Exception) {
        }
        codec = null
    }

    private fun imageToJpeg(image: Image): ByteArray? {
        if (image.format != ImageFormat.YUV_420_888) return null
        val nv21 = yuvToNv21(image)
        val yuv = YuvImage(nv21, ImageFormat.NV21, image.width, image.height, null)
        val stream = ByteArrayOutputStream()
        val ok = yuv.compressToJpeg(Rect(0, 0, image.width, image.height), 80, stream)
        return if (ok) stream.toByteArray() else null
    }

    private fun yuvToNv21(image: Image): ByteArray {
        val width = image.width
        val height = image.height
        val yPlane = image.planes[0]
        val uPlane = image.planes[1]
        val vPlane = image.planes[2]
        val nv21 = ByteArray(width * height * 3 / 2)
        copyPlane(yPlane, nv21, 0, width, height, 1)
        val chroma = width * height
        val u = uPlane.buffer
        val v = vPlane.buffer
        val uRow = uPlane.rowStride
        val vRow = vPlane.rowStride
        val uPix = uPlane.pixelStride
        val vPix = vPlane.pixelStride
        var out = chroma
        for (row in 0 until height / 2) {
            for (col in 0 until width / 2) {
                val uIndex = row * uRow + col * uPix
                val vIndex = row * vRow + col * vPix
                nv21[out++] = if (vIndex < v.limit()) v.get(vIndex) else 0
                nv21[out++] = if (uIndex < u.limit()) u.get(uIndex) else 0
            }
        }
        return nv21
    }

    private fun copyPlane(plane: Image.Plane, dest: ByteArray, destOffset: Int, width: Int, height: Int, pixelStride: Int) {
        val buffer = plane.buffer
        val rowStride = plane.rowStride
        val srcPix = plane.pixelStride
        var out = destOffset
        for (row in 0 until height) {
            var src = row * rowStride
            for (col in 0 until width) {
                dest[out++] = if (src < buffer.limit()) buffer.get(src) else 0
                src += srcPix
            }
        }
    }
}

private class Unpacked(
    val key: Boolean,
    val width: Int,
    val height: Int,
    val header: ByteArray,
    val sample: ByteArray,
)

private fun unpack(packet: ByteArray): Unpacked? {
    if (packet.size < 14) return null
    val view = ByteBuffer.wrap(packet).order(java.nio.ByteOrder.LITTLE_ENDIAN)
    if (view.get().toInt() != 1) return null
    val key = view.get().toInt() != 0
    val width = view.int
    val height = view.int
    val headerLength = view.int
    if (headerLength !in 0..4096 || width !in 2..7680 || height !in 2..4320) return null
    if (view.remaining() < headerLength + 4) return null
    val header = ByteArray(headerLength)
    view.get(header)
    val sampleLength = view.int
    if (sampleLength <= 0 || sampleLength > 8_000_000 || view.remaining() < sampleLength) return null
    val sample = ByteArray(sampleLength)
    view.get(sample)
    return Unpacked(key, width, height, header, sample)
}

private fun toAnnexB(header: ByteArray, sample: ByteArray): ByteArray {
    val head = csd(header) ?: ByteArray(0)
    val body = if (hasStart(sample)) sample else lengthPrefixedToAnnex(sample)
    return head + body
}

private fun csd(header: ByteArray): ByteArray? {
    if (header.isEmpty()) return null
    if (hasStart(header)) return header
    if (header[0] != 1.toByte() || header.size < 7) return null
    val out = ByteArrayOutputStream()
    var cursor = 5
    val spsCount = header[cursor].toInt() and 0x1f
    cursor++
    repeat(spsCount) {
        if (cursor + 2 > header.size) return null
        val length = ((header[cursor].toInt() and 0xff) shl 8) or (header[cursor + 1].toInt() and 0xff)
        cursor += 2
        if (length < 0 || cursor + length > header.size) return null
        out.write(byteArrayOf(0, 0, 0, 1))
        out.write(header, cursor, length)
        cursor += length
    }
    if (cursor >= header.size) return out.toByteArray()
    val ppsCount = header[cursor].toInt() and 0xff
    cursor++
    repeat(ppsCount) {
        if (cursor + 2 > header.size) return out.toByteArray()
        val length = ((header[cursor].toInt() and 0xff) shl 8) or (header[cursor + 1].toInt() and 0xff)
        cursor += 2
        if (cursor + length > header.size) return out.toByteArray()
        out.write(byteArrayOf(0, 0, 0, 1))
        out.write(header, cursor, length)
        cursor += length
    }
    return out.toByteArray()
}

private fun lengthPrefixedToAnnex(sample: ByteArray): ByteArray {
    val out = ByteArrayOutputStream()
    var cursor = 0
    var converted = 0
    while (cursor + 4 <= sample.size && converted < 64) {
        val length = ((sample[cursor].toInt() and 0xff) shl 24) or
            ((sample[cursor + 1].toInt() and 0xff) shl 16) or
            ((sample[cursor + 2].toInt() and 0xff) shl 8) or
            (sample[cursor + 3].toInt() and 0xff)
        cursor += 4
        if (length <= 0 || cursor + length > sample.size) break
        out.write(byteArrayOf(0, 0, 0, 1))
        out.write(sample, cursor, length)
        cursor += length
        converted++
    }
    return if (converted == 0) byteArrayOf(0, 0, 0, 1) + sample else out.toByteArray()
}

private fun hasStart(data: ByteArray): Boolean {
    if (data.size >= 4 && data[0] == 0.toByte() && data[1] == 0.toByte() && data[2] == 0.toByte() && data[3] == 1.toByte()) {
        return true
    }
    return data.size >= 3 && data[0] == 0.toByte() && data[1] == 0.toByte() && data[2] == 1.toByte()
}
