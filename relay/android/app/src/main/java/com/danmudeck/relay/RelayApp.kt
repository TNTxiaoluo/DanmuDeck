package com.danmudeck.relay

import android.app.Application
import com.google.android.material.color.DynamicColors

class RelayApp : Application() {
    override fun onCreate() {
        super.onCreate()
        Store.init(this)
        Screenshots.init(this)
        RelayHub.logFile = java.io.File(filesDir, "relay.log")
        // Material You: wallpaper-based colors on Android 12+.
        DynamicColors.applyToActivitiesIfAvailable(this)
    }
}
