package io.kitsune.snap2board

import android.util.Log
import java.io.File
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale

object HubLog {
    private const val TAG = "Snap2Board"
    private val lines = ArrayDeque<String>()
    private val listeners = mutableSetOf<(String) -> Unit>()
    private val time = SimpleDateFormat("HH:mm:ss.SSS", Locale.US)
    private var file: File? = null

    @Synchronized
    fun initialize(directory: File) {
        if (!directory.exists()) directory.mkdirs()
        file = File(directory, "sync.log")
    }

    @Synchronized
    fun log(message: String) {
        Log.i(TAG, message)
        val line = "${time.format(Date())} $message"
        lines.addLast(line)
        while (lines.size > 200) lines.removeFirst()
        file?.let { target ->
            runCatching {
                if (target.length() > 2 * 1024 * 1024) {
                    File(target.parentFile, "sync.log.old").delete()
                    target.renameTo(File(target.parentFile, "sync.log.old"))
                }
                target.appendText("$line\n")
            }
        }
        listeners.toList().forEach { it(line) }
    }

    @Synchronized
    fun snapshot(): List<String> = lines.toList()

    @Synchronized
    fun clear() = lines.clear()

    @Synchronized
    fun addListener(listener: (String) -> Unit) {
        listeners.add(listener)
    }

    @Synchronized
    fun removeListener(listener: (String) -> Unit) {
        listeners.remove(listener)
    }
}
