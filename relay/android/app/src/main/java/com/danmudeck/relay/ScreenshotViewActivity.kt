package com.danmudeck.relay

import android.content.Intent
import android.os.Bundle
import android.view.View
import android.widget.ImageView
import android.widget.TextView
import android.widget.Toast
import androidx.appcompat.app.AppCompatActivity
import androidx.core.content.FileProvider
import androidx.core.view.ViewCompat
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.updatePadding
import com.google.android.material.button.MaterialButton
import com.google.android.material.dialog.MaterialAlertDialogBuilder
import java.io.File
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale

// One screenshot full screen: 保存到相册 / 分享 / 删除. Tap toggles the bar.
class ScreenshotViewActivity : AppCompatActivity() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        WindowCompat.setDecorFitsSystemWindows(window, false)
        setContentView(R.layout.activity_screenshot_view)
        val path = intent.getStringExtra("path") ?: return finish()
        val shot = Screenshots.list().firstOrNull { it.file.path == path } ?: return finish()
        val bar = findViewById<View>(R.id.bar)
        ViewCompat.setOnApplyWindowInsetsListener(bar) { v, insets ->
            v.updatePadding(bottom = insets.getInsets(WindowInsetsCompat.Type.systemBars()).bottom + 16)
            insets
        }
        val image = findViewById<ImageView>(R.id.image)
        Thread {
            val bitmap = try { Screenshots.thumbnail(shot.file, 2560) } catch (e: Exception) { null }
            image.post { image.setImageBitmap(bitmap) }
        }.start()
        image.setOnClickListener { bar.visibility = if (bar.visibility == View.VISIBLE) View.GONE else View.VISIBLE }
        findViewById<TextView>(R.id.caption).text = shot.title.ifBlank { shot.file.name }
        findViewById<TextView>(R.id.meta).text = listOf(shot.from, SimpleDateFormat("yyyy-MM-dd HH:mm", Locale.getDefault()).format(Date(shot.time)))
            .filter { it.isNotBlank() }.joinToString(" · ")

        findViewById<MaterialButton>(R.id.save).setOnClickListener { button ->
            button.isEnabled = false
            Thread {
                val ok = Screenshots.saveToGallery(applicationContext, shot)
                runOnUiThread {
                    button.isEnabled = true
                    Toast.makeText(this, if (ok) R.string.screenshot_saved else R.string.screenshot_save_failed, Toast.LENGTH_SHORT).show()
                }
            }.start()
        }
        findViewById<MaterialButton>(R.id.share).setOnClickListener {
            val uri = FileProvider.getUriForFile(this, "$packageName.files", File(path))
            startActivity(Intent.createChooser(Intent(Intent.ACTION_SEND).setType("image/png")
                .putExtra(Intent.EXTRA_STREAM, uri).addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION), null))
        }
        findViewById<MaterialButton>(R.id.delete).setOnClickListener {
            MaterialAlertDialogBuilder(this)
                .setMessage(R.string.screenshot_delete_confirm)
                .setNegativeButton(R.string.cancel, null)
                .setPositiveButton(R.string.screenshot_delete) { _, _ ->
                    Screenshots.delete(shot)
                    RelayHub.changed()
                    finish()
                }
                .show()
        }
    }
}
