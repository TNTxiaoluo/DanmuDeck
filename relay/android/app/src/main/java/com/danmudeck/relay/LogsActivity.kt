package com.danmudeck.relay

import android.content.Intent
import android.os.Bundle
import android.text.format.Formatter
import android.view.View
import android.view.ViewGroup
import android.widget.LinearLayout
import android.widget.TextView
import androidx.appcompat.app.AppCompatActivity
import androidx.core.content.FileProvider
import androidx.core.view.ViewCompat
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.updatePadding
import androidx.recyclerview.widget.LinearLayoutManager
import androidx.recyclerview.widget.RecyclerView
import com.google.android.material.appbar.CollapsingToolbarLayout
import com.google.android.material.appbar.MaterialToolbar
import com.google.android.material.dialog.MaterialAlertDialogBuilder
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale

// 日志: diagnostic log bundles (zip) sent from the console, newest first.
// Tap shares one (to the developer), long press deletes it.
class LogsActivity : AppCompatActivity() {
    private lateinit var list: RecyclerView
    private lateinit var empty: TextView
    private var logs: List<Screenshots.Shot> = emptyList()
    private val listener: () -> Unit = { reload() }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        WindowCompat.setDecorFitsSystemWindows(window, false)
        setContentView(R.layout.activity_screenshots)
        findViewById<MaterialToolbar>(R.id.toolbar).apply {
            setNavigationIcon(androidx.appcompat.R.drawable.abc_ic_ab_back_material)
            setNavigationOnClickListener { finish() }
        }
        (findViewById<MaterialToolbar>(R.id.toolbar).parent as? CollapsingToolbarLayout)?.title = getString(R.string.logs_title)
        list = findViewById(R.id.grid)
        empty = findViewById(R.id.empty)
        empty.setText(R.string.logs_empty)
        ViewCompat.setOnApplyWindowInsetsListener(list) { v, insets ->
            v.updatePadding(bottom = insets.getInsets(WindowInsetsCompat.Type.systemBars()).bottom + 12)
            insets
        }
        list.layoutManager = LinearLayoutManager(this)
        list.adapter = Adapter()
    }

    override fun onStart() {
        super.onStart()
        RelayHub.addListener(listener)
        reload()
    }

    override fun onStop() {
        RelayHub.removeListener(listener)
        super.onStop()
    }

    private fun reload() {
        logs = Screenshots.logs()
        empty.visibility = if (logs.isEmpty()) View.VISIBLE else View.GONE
        @Suppress("NotifyDataSetChanged") list.adapter?.notifyDataSetChanged()
    }

    private fun share(log: Screenshots.Shot) {
        val uri = FileProvider.getUriForFile(this, "$packageName.files", log.file)
        startActivity(Intent.createChooser(Intent(Intent.ACTION_SEND).setType("application/zip")
            .putExtra(Intent.EXTRA_STREAM, uri).putExtra(Intent.EXTRA_SUBJECT, log.title.ifBlank { log.file.name })
            .addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION), null))
    }

    private fun delete(log: Screenshots.Shot) {
        MaterialAlertDialogBuilder(this)
            .setMessage(R.string.logs_delete_confirm)
            .setNegativeButton(R.string.cancel, null)
            .setPositiveButton(R.string.screenshot_delete) { _, _ -> Screenshots.delete(log); RelayHub.changed(); reload() }
            .show()
    }

    private class Holder(view: LinearLayout, val title: TextView, val meta: TextView) : RecyclerView.ViewHolder(view)

    private inner class Adapter : RecyclerView.Adapter<RecyclerView.ViewHolder>() {
        private val format = SimpleDateFormat("MM-dd HH:mm", Locale.getDefault())

        override fun getItemViewType(position: Int) = if (position == 0) 0 else 1

        override fun onCreateViewHolder(parent: ViewGroup, viewType: Int): RecyclerView.ViewHolder {
            val density = parent.resources.displayMetrics.density
            if (viewType == 0) {
                val hint = TextView(parent.context).apply {
                    setText(R.string.logs_hint)
                    setPadding((8 * density).toInt(), (4 * density).toInt(), (8 * density).toInt(), (12 * density).toInt())
                    setTextAppearance(com.google.android.material.R.style.TextAppearance_Material3_BodyMedium)
                }
                return object : RecyclerView.ViewHolder(hint) {}
            }
            val row = LinearLayout(parent.context).apply {
                orientation = LinearLayout.VERTICAL
                layoutParams = RecyclerView.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT)
                val pad = (12 * density).toInt()
                setPadding(pad, pad, pad, pad)
                isClickable = true; isFocusable = true; isLongClickable = true
                val attrs = context.obtainStyledAttributes(intArrayOf(android.R.attr.selectableItemBackground))
                background = attrs.getDrawable(0)
                attrs.recycle()
            }
            val title = TextView(parent.context).apply { setTextAppearance(com.google.android.material.R.style.TextAppearance_Material3_TitleMedium) }
            val meta = TextView(parent.context).apply { setTextAppearance(com.google.android.material.R.style.TextAppearance_Material3_BodySmall) }
            row.addView(title); row.addView(meta)
            return Holder(row, title, meta)
        }

        override fun getItemCount() = if (logs.isEmpty()) 0 else logs.size + 1

        override fun onBindViewHolder(holder: RecyclerView.ViewHolder, position: Int) {
            if (holder !is Holder) return
            val log = logs[position - 1]
            holder.title.text = log.title.ifBlank { log.file.name }
            holder.meta.text = listOf(log.from, format.format(Date(log.time)), Formatter.formatShortFileSize(this@LogsActivity, log.file.length()))
                .filter { it.isNotBlank() }.joinToString(" · ")
            holder.itemView.setOnClickListener { share(log) }
            holder.itemView.setOnLongClickListener { delete(log); true }
        }
    }
}
