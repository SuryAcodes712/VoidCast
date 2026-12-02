package com.suryacast.companion

import android.accessibilityservice.AccessibilityService
import android.accessibilityservice.GestureDescription
import android.content.Context
import android.content.Intent
import android.graphics.Path
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.util.DisplayMetrics
import android.view.WindowManager
import android.view.accessibility.AccessibilityEvent

/**
 * Opt-in AccessibilityService that injects PC mouse clicks/drags received over
 * the control socket into the Android UI without requiring ADB or root.
 */
class SuryacastAccessibilityService : AccessibilityService() {

    companion object {
        const val ACTION_DOWN: Byte = 0
        const val ACTION_UP: Byte = 1
        const val ACTION_MOVE: Byte = 2

        private const val KEYCODE_HOME = 3
        private const val KEYCODE_BACK = 4
        private const val KEYCODE_APP_SWITCH = 187

        @Volatile
        private var instance: SuryacastAccessibilityService? = null

        fun isEnabled(): Boolean = instance != null

        fun dispatchTouch(action: Byte, normX: Float, normY: Float) {
            instance?.handleTouch(action, normX, normY)
        }

        fun performNavKey(keyCode: Int) {
            val svc = instance ?: return
            when (keyCode) {
                KEYCODE_BACK -> svc.performGlobalAction(GLOBAL_ACTION_BACK)
                KEYCODE_HOME -> svc.performGlobalAction(GLOBAL_ACTION_HOME)
                KEYCODE_APP_SWITCH -> svc.performGlobalAction(GLOBAL_ACTION_RECENTS)
            }
        }
    }

    private val mainHandler = Handler(Looper.getMainLooper())
    private var currentStroke: GestureDescription.StrokeDescription? = null
    private var isGestureInFlight = false
    private var lastX = 0f
    private var lastY = 0f
    private var pendingMove: Pair<Float, Float>? = null
    private var pendingUp: Pair<Float, Float>? = null

    override fun onServiceConnected() {
        super.onServiceConnected()
        instance = this
    }

    override fun onUnbind(intent: Intent?): Boolean {
        if (instance === this) {
            instance = null
        }
        resetGestureState()
        return super.onUnbind(intent)
    }

    override fun onDestroy() {
        if (instance === this) {
            instance = null
        }
        resetGestureState()
        super.onDestroy()
    }

    override fun onAccessibilityEvent(event: AccessibilityEvent?) {
        // Not needed for gesture injection
    }

    override fun onInterrupt() {
        resetGestureState()
    }

    private fun resetGestureState() {
        mainHandler.post {
            currentStroke = null
            isGestureInFlight = false
            pendingMove = null
            pendingUp = null
        }
    }

    private fun handleTouch(action: Byte, normX: Float, normY: Float) {
        val (screenW, screenH) = getScreenDimensions()
        val px = (normX.coerceIn(0f, 1f) * (screenW - 1).coerceAtLeast(1)).coerceIn(0f, (screenW - 1).toFloat())
        val py = (normY.coerceIn(0f, 1f) * (screenH - 1).coerceAtLeast(1)).coerceIn(0f, (screenH - 1).toFloat())

        mainHandler.post {
            when (action) {
                ACTION_DOWN -> onTouchDown(px, py)
                ACTION_MOVE -> onTouchMove(px, py)
                ACTION_UP -> onTouchUp(px, py)
            }
        }
    }

    private fun onTouchDown(x: Float, y: Float) {
        lastX = x
        lastY = y
        pendingMove = null
        pendingUp = null

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            val path = Path().apply { moveTo(x, y) }
            val stroke = GestureDescription.StrokeDescription(path, 0L, 16L, true)
            currentStroke = stroke
            isGestureInFlight = true
            val gesture = GestureDescription.Builder().addStroke(stroke).build()
            if (!dispatchGesture(gesture, gestureCallback, mainHandler)) {
                currentStroke = null
                isGestureInFlight = false
            }
        }
    }

    private fun onTouchMove(x: Float, y: Float) {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.O || currentStroke == null) return
        pendingMove = x to y
        if (!isGestureInFlight) {
            flushPendingGestureStep()
        }
    }

    private fun onTouchUp(x: Float, y: Float) {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.O) {
            // Fallback for API 24-25: dispatch a single tap at release coordinates
            val path = Path().apply { moveTo(x, y) }
            val tap = GestureDescription.StrokeDescription(path, 0L, 30L)
            dispatchGesture(GestureDescription.Builder().addStroke(tap).build(), null, mainHandler)
            return
        }

        if (currentStroke == null) return
        pendingMove = null
        pendingUp = x to y
        if (!isGestureInFlight) {
            flushPendingGestureStep()
        }
    }

    private fun flushPendingGestureStep() {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.O) return
        val active = currentStroke ?: return

        val upTarget = pendingUp
        if (upTarget != null) {
            pendingUp = null
            pendingMove = null
            val (tx, ty) = upTarget
            val path = Path().apply {
                moveTo(lastX, lastY)
                lineTo(tx, ty)
            }
            lastX = tx
            lastY = ty
            val finalStroke = active.continueStroke(path, 0L, 16L, false)
            currentStroke = null
            isGestureInFlight = true
            if (!dispatchGesture(GestureDescription.Builder().addStroke(finalStroke).build(), gestureCallback, mainHandler)) {
                isGestureInFlight = false
            }
            return
        }

        val moveTarget = pendingMove
        if (moveTarget != null) {
            pendingMove = null
            val (tx, ty) = moveTarget
            val path = Path().apply {
                moveTo(lastX, lastY)
                lineTo(tx, ty)
            }
            lastX = tx
            lastY = ty
            val nextStroke = active.continueStroke(path, 0L, 16L, true)
            currentStroke = nextStroke
            isGestureInFlight = true
            if (!dispatchGesture(GestureDescription.Builder().addStroke(nextStroke).build(), gestureCallback, mainHandler)) {
                currentStroke = null
                isGestureInFlight = false
            }
        }
    }

    private val gestureCallback = object : GestureResultCallback() {
        override fun onCompleted(gestureDescription: GestureDescription?) {
            isGestureInFlight = false
            flushPendingGestureStep()
        }

        override fun onCancelled(gestureDescription: GestureDescription?) {
            isGestureInFlight = false
            currentStroke = null
            pendingMove = null
            pendingUp = null
        }
    }

    private fun getScreenDimensions(): Pair<Int, Int> {
        val wm = getSystemService(Context.WINDOW_SERVICE) as WindowManager
        return if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            val bounds = wm.currentWindowMetrics.bounds
            bounds.width().coerceAtLeast(1) to bounds.height().coerceAtLeast(1)
        } else {
            val metrics = DisplayMetrics()
            @Suppress("DEPRECATION")
            wm.defaultDisplay.getRealMetrics(metrics)
            metrics.widthPixels.coerceAtLeast(1) to metrics.heightPixels.coerceAtLeast(1)
        }
    }
}
