package com.decimaltech.lookit.lookit

import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.media.MediaScannerConnection
import android.net.Uri
import android.os.Build
import android.os.Environment
import android.os.StatFs
import android.os.storage.StorageManager
import android.provider.Settings
import androidx.core.app.NotificationCompat
import androidx.core.content.ContextCompat
import io.flutter.plugin.common.BinaryMessenger
import io.flutter.plugin.common.MethodChannel
import java.io.File

/**
 * Channel "lookit/storage": the "All files access" permission, the readable storage volumes,
 * free space and the media scanner. Channel "lookit/notify": the "someone wants to connect" alert.
 */
object StorageBridge {
    private const val CallChannel = "lookit_calls"
    private const val CallId = 7101

    /** API 30 and up: "All files access". Older: the storage permission. */
    fun hasAllFiles(context: Context): Boolean {
        if (Build.VERSION.SDK_INT >= 30) return Environment.isExternalStorageManager()
        return ContextCompat.checkSelfPermission(context, android.Manifest.permission.READ_EXTERNAL_STORAGE) == PackageManager.PERMISSION_GRANTED &&
            ContextCompat.checkSelfPermission(context, android.Manifest.permission.WRITE_EXTERNAL_STORAGE) == PackageManager.PERMISSION_GRANTED
    }

    fun bind(messenger: BinaryMessenger, app: Context) {
        MethodChannel(messenger, "lookit/storage").setMethodCallHandler { call, result ->
            try {
                when (call.method) {
                    "hasAllFiles" -> result.success(hasAllFiles(app))
                    "openSettings" -> {
                        openSettings(app)
                        result.success(null)
                    }
                    "volumes" -> result.success(volumes(app))
                    "scan" -> {
                        val path = call.argument<String>("path") ?: ""
                        if (path.isNotEmpty()) MediaScannerConnection.scanFile(app, arrayOf(path), null, null)
                        result.success(null)
                    }
                    "free" -> result.success(free(call.argument<String>("path") ?: ""))
                    "folders" -> result.success(folders())
                    else -> result.notImplemented()
                }
            } catch (ex: Exception) {
                result.error("storage", ex.javaClass.simpleName, null)
            }
        }
        MethodChannel(messenger, "lookit/notify").setMethodCallHandler { call, result ->
            try {
                when (call.method) {
                    "question" -> {
                        showQuestion(app, call.argument<String>("title") ?: "Someone wants to connect")
                        result.success(null)
                    }
                    "ask" -> {
                        MainActivity.current?.askNotificationsOnce()
                        result.success(null)
                    }
                    "clear" -> {
                        (app.getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager).cancel(CallId)
                        result.success(null)
                    }
                    else -> result.notImplemented()
                }
            } catch (ex: Exception) {
                result.error("notify", ex.javaClass.simpleName, null)
            }
        }
    }

    private fun openSettings(app: Context) {
        // Android 10 and older: the normal permission dialog. The settings page only when the
        // person already said "Don't allow" for good (the dialog would not appear again).
        if (Build.VERSION.SDK_INT < 30) {
            val activity = MainActivity.current
            if (activity != null && activity.askLegacyStorage()) return
        }
        val intent = if (Build.VERSION.SDK_INT >= 30) {
            Intent(Settings.ACTION_MANAGE_APP_ALL_FILES_ACCESS_PERMISSION, Uri.parse("package:${app.packageName}"))
        } else {
            Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS, Uri.parse("package:${app.packageName}"))
        }
        intent.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        try {
            val activity = MainActivity.current
            if (activity != null) activity.startActivity(intent) else app.startActivity(intent)
        } catch (_: Exception) {
            val fallback = Intent(Settings.ACTION_MANAGE_ALL_FILES_ACCESS_PERMISSION).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
            app.startActivity(fallback)
        }
    }

    /** The phone's own storage and each memory card or USB drive that can really be read. */
    private fun volumes(app: Context): List<Map<String, Any>> {
        val out = ArrayList<Map<String, Any>>()
        val manager = app.getSystemService(Context.STORAGE_SERVICE) as StorageManager
        for (volume in manager.storageVolumes) {
            if (volume.state != Environment.MEDIA_MOUNTED) continue
            val dir: File? = if (Build.VERSION.SDK_INT >= 30) volume.directory else if (volume.isPrimary) Environment.getExternalStorageDirectory() else null
            if (dir == null || !dir.canRead()) continue
            val name = if (volume.isPrimary) "Phone storage" else (volume.getDescription(app) ?: "Memory card")
            out.add(mapOf("name" to name, "path" to dir.absolutePath, "removable" to volume.isRemovable))
        }
        return out
    }

    private fun free(path: String): Long? {
        var dir: File? = File(path)
        while (dir != null && !dir.exists()) dir = dir.parentFile
        if (dir == null) return null
        return StatFs(dir.absolutePath).availableBytes
    }

    private fun folders(): Map<String, String> {
        val out = HashMap<String, String>()
        out["Downloads"] = Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DOWNLOADS).absolutePath
        out["Pictures"] = Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_PICTURES).absolutePath
        out["Documents"] = Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DOCUMENTS).absolutePath
        out["Movies"] = Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_MOVIES).absolutePath
        out["Music"] = Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_MUSIC).absolutePath
        return out
    }

    private fun showQuestion(app: Context, title: String) {
        if (Build.VERSION.SDK_INT >= 33 &&
            ContextCompat.checkSelfPermission(app, android.Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED
        ) return
        val manager = app.getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager
        if (Build.VERSION.SDK_INT >= 26) {
            manager.createNotificationChannel(NotificationChannel(CallChannel, "Connection requests", NotificationManager.IMPORTANCE_HIGH))
        }
        val open = Intent(app, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP)
        val pending = PendingIntent.getActivity(app, 0, open, PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE)
        val notification = NotificationCompat.Builder(app, CallChannel)
            .setSmallIcon(app.applicationInfo.icon)
            .setContentTitle("Someone wants to connect")
            .setContentText(title)
            .setPriority(NotificationCompat.PRIORITY_HIGH)
            .setCategory(NotificationCompat.CATEGORY_MESSAGE)
            .setAutoCancel(true)
            .setContentIntent(pending)
            .build()
        manager.notify(CallId, notification)
    }
}
