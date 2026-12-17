package com.decimaltech.lookit.lookit

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.net.wifi.WifiManager
import android.os.Build
import android.os.IBinder
import android.os.PowerManager
import androidx.core.app.NotificationCompat
import androidx.core.app.ServiceCompat
import io.flutter.plugin.common.MethodChannel

object KeepAliveBridge {
    var channel: MethodChannel? = null
}

/** What the notification shows. Dart sends it; the service never decides it. */
class KeepState(
    val title: String,
    val text: String,
    val busy: Boolean,
    val name: String?,
    val progress: Int,
    val id: String?,
)

class KeepAliveService : android.app.Service() {
    private var wake: PowerManager.WakeLock? = null
    private var wifi: WifiManager.WifiLock? = null
    private var last: KeepState? = null

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        instance = this
        // The system restarted us without a request: there is nothing to keep alive.
        if (intent == null) {
            shutdown()
            return START_NOT_STICKY
        }
        when (intent.action) {
            Stop -> shutdown()
            Cancel -> KeepAliveBridge.channel?.invokeMethod("cancelled", intent.getStringExtra(CancelId) ?: "")
            else -> {
                val state = stateOf(intent)
                last = state
                try {
                    val notification = notification(state)
                    if (Build.VERSION.SDK_INT >= 29) {
                        ServiceCompat.startForeground(this, NoteId, notification, ServiceInfo.FOREGROUND_SERVICE_TYPE_DATA_SYNC)
                    } else {
                        startForeground(NoteId, notification)
                    }
                    locks(state.busy)
                    // a stop that came while we were starting (startForeground had to be called first)
                    if (!wanted) shutdown()
                } catch (_: Exception) {
                    // not allowed to run in the foreground right now
                    shutdown()
                }
            }
        }
        return START_NOT_STICKY
    }

    /** The service is already running: change the notification in place. */
    fun update(state: KeepState) {
        last = state
        try {
            getSystemService(NotificationManager::class.java).notify(NoteId, notification(state))
        } catch (_: Exception) {
        }
        locks(state.busy)
    }

    /** Android 15 ends a data-sync service after about six hours. Tell Dart and stop cleanly. */
    override fun onTimeout(startId: Int, fgsType: Int) {
        KeepAliveBridge.channel?.invokeMethod("timeout", null)
        shutdown()
    }

    override fun onTimeout(startId: Int) {
        KeepAliveBridge.channel?.invokeMethod("timeout", null)
        shutdown()
    }

    fun shutdown() {
        if (instance === this) instance = null
        releaseLocks()
        try {
            ServiceCompat.stopForeground(this, ServiceCompat.STOP_FOREGROUND_REMOVE)
        } catch (_: Exception) {
        }
        stopSelf()
    }

    override fun onDestroy() {
        releaseLocks()
        if (instance === this) instance = null
        super.onDestroy()
    }

    private fun stateOf(intent: Intent): KeepState = KeepState(
        intent.getStringExtra(Title) ?: "Lookit",
        intent.getStringExtra(Text) ?: "Connected",
        intent.getBooleanExtra(Busy, false),
        intent.getStringExtra(Name),
        intent.getIntExtra(Progress, -1),
        intent.getStringExtra(CancelId),
    )

    private fun locks(busy: Boolean) {
        if (!busy) {
            releaseLocks()
            return
        }
        try {
            val power = getSystemService(Context.POWER_SERVICE) as PowerManager
            val lock = wake ?: power.newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "lookit:copy").also {
                it.setReferenceCounted(false)
                wake = it
            }
            // Re-armed on every update while files move; ends on its own if updates stop.
            lock.acquire(10 * 60 * 1000L)
            val manager = applicationContext.getSystemService(Context.WIFI_SERVICE) as WifiManager
            val wl = wifi ?: manager.createWifiLock(
                @Suppress("DEPRECATION") WifiManager.WIFI_MODE_FULL_HIGH_PERF,
                "lookit:copy",
            ).also {
                it.setReferenceCounted(false)
                wifi = it
            }
            if (!wl.isHeld) wl.acquire()
        } catch (_: Exception) {
        }
    }

    private fun releaseLocks() {
        try {
            if (wake?.isHeld == true) wake?.release()
        } catch (_: Exception) {
        }
        try {
            if (wifi?.isHeld == true) wifi?.release()
        } catch (_: Exception) {
        }
    }

    private fun notification(state: KeepState): Notification {
        val manager = getSystemService(NotificationManager::class.java)
        if (Build.VERSION.SDK_INT >= 26) {
            manager.createNotificationChannel(
                NotificationChannel(Channel, "Lookit connections and copies", NotificationManager.IMPORTANCE_LOW)
            )
        }
        val title = if (state.busy && !state.name.isNullOrEmpty()) "Copying ${state.name}" else state.title
        val builder = NotificationCompat.Builder(this, Channel)
            .setSmallIcon(if (state.busy) android.R.drawable.stat_sys_download else android.R.drawable.stat_notify_sync_noanim)
            .setContentTitle(title)
            .setContentText(state.text)
            .setOngoing(true)
            .setOnlyAlertOnce(true)
            .setSilent(true)
            .setForegroundServiceBehavior(NotificationCompat.FOREGROUND_SERVICE_IMMEDIATE)
        val open = packageManager.getLaunchIntentForPackage(packageName)
        if (open != null) {
            open.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_RESET_TASK_IF_NEEDED)
            builder.setContentIntent(PendingIntent.getActivity(this, 0, open, PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT))
        }
        if (state.busy && state.progress in 0..100) {
            builder.setProgress(100, state.progress, false)
        }
        if (state.busy && !state.id.isNullOrEmpty()) {
            val cancel = Intent(this, KeepAliveService::class.java)
                .setAction(Cancel)
                .putExtra(CancelId, state.id)
            val pending = PendingIntent.getService(
                this,
                1,
                cancel,
                PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT,
            )
            builder.addAction(android.R.drawable.ic_menu_close_clear_cancel, "Cancel", pending)
        }
        return builder.build()
    }

    companion object {
        const val NoteId = 7
        const val Channel = "lookit-copy"
        const val Title = "title"
        const val Text = "text"
        const val Busy = "busy"
        const val Name = "name"
        const val Progress = "progress"
        const val CancelId = "id"
        const val Stop = "stop"
        const val Cancel = "cancel"

        @Volatile
        var instance: KeepAliveService? = null

        /** False after a stop request. Set before the service is started, checked when it has started. */
        @Volatile
        var wanted = false
    }
}
