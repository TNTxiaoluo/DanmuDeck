package com.danmudeck.relay

import android.app.Activity
import android.content.Intent
import android.os.Bundle
import android.widget.Toast

// 分享 → 投到弹幕舱: turns a shared 哔哩哔哩 link into a Play command for the
// console that most recently had focus.
class ShareActivity : Activity() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        val text = if (intent?.action == Intent.ACTION_SEND) intent.getStringExtra(Intent.EXTRA_TEXT) ?: "" else ""
        val app = applicationContext
        finish()
        if (!RelayHub.running && Store.serviceEnabled) RelayService.start(app)
        Thread {
            val result = ShareLink.resolve(text)
            val message = when (result) {
                is ShareLink.Result.NotFound -> app.getString(R.string.share_not_found)
                is ShareLink.Result.Unsupported -> app.getString(R.string.share_unsupported, result.label)
                is ShareLink.Result.Play -> {
                    val target = RelayHub.target()
                    if (target == null) app.getString(R.string.share_no_device)
                    else {
                        RelayHub.sendCommand("Play", result.params)
                        app.getString(R.string.share_sent, target.name, result.label)
                    }
                }
            }
            RelayHub.record("分享：$message")
            android.os.Handler(android.os.Looper.getMainLooper()).post { Toast.makeText(app, message, Toast.LENGTH_LONG).show() }
        }.start()
    }
}
