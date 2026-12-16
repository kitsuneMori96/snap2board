package io.kitsune.snap2board

import java.util.concurrent.locks.ReentrantLock
import kotlin.concurrent.withLock

/**
 * 单连接 SSE 事件协调器：任意时刻只允许一个订阅者，持久化产生的新条目只发布 seq。
 * 多个条目来不及发送时只保留最新 seq，客户端收到后按游标拉取索引即可。
 */
class EventStream {

    class Session internal constructor() {
        private val lock = ReentrantLock()
        private val changed = lock.newCondition()
        private var pendingSeq = 0L
        private var closed = false

        internal fun offer(seq: Long) {
            lock.withLock {
                if (closed) return
                if (seq > pendingSeq) pendingSeq = seq
                changed.signalAll()
            }
        }

        /** 等待下一条 seq；超时返回 null，连接被关闭/线程被中断时抛 InterruptedException。 */
        @Throws(InterruptedException::class)
        fun poll(timeoutMs: Long): Long? {
            lock.lockInterruptibly()
            try {
                val deadline = System.nanoTime() + timeoutMs.coerceAtLeast(0L) * 1_000_000L
                while (true) {
                    if (closed) throw InterruptedException("closed")
                    if (pendingSeq > 0) {
                        val seq = pendingSeq
                        pendingSeq = 0
                        return seq
                    }
                    val remaining = deadline - System.nanoTime()
                    if (remaining <= 0) return null
                    changed.awaitNanos(remaining)
                }
            } finally {
                lock.unlock()
            }
        }

        fun close() {
            lock.withLock {
                closed = true
                changed.signalAll()
            }
        }
    }

    private val lock = Any()
    private var active: Session? = null

    fun tryAcquire(): Session? = synchronized(lock) {
        if (active != null) return null
        val session = Session()
        active = session
        session
    }

    fun release(session: Session) {
        synchronized(lock) {
            if (active === session) active = null
        }
        session.close()
    }

    fun publish(seq: Long) {
        val session = synchronized(lock) { active }
        session?.offer(seq)
    }

    /** 服务停止或监听重启时立即释放占位，并唤醒唯一订阅者退出。 */
    fun closeActive() {
        val session = synchronized(lock) {
            val current = active
            active = null
            current
        }
        session?.close()
    }
}
