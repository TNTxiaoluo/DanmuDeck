package com.danmudeck.relay

import android.content.Intent
import android.os.Bundle
import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import android.widget.ImageView
import android.widget.TextView
import androidx.appcompat.app.AppCompatActivity
import androidx.core.view.ViewCompat
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.updatePadding
import androidx.recyclerview.widget.GridLayoutManager
import androidx.recyclerview.widget.RecyclerView
import com.google.android.material.appbar.MaterialToolbar
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale
import java.util.concurrent.Executors

// 截图: pictures sent from the console, newest first.
class ScreenshotsActivity : AppCompatActivity() {
    private lateinit var grid: RecyclerView
    private lateinit var empty: View
    private var shots: List<Screenshots.Shot> = emptyList()
    private val loader = Executors.newFixedThreadPool(2)
    private val listener: () -> Unit = { reload() }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        WindowCompat.setDecorFitsSystemWindows(window, false)
        setContentView(R.layout.activity_screenshots)
        findViewById<MaterialToolbar>(R.id.toolbar).apply {
            setNavigationIcon(androidx.appcompat.R.drawable.abc_ic_ab_back_material)
            setNavigationOnClickListener { finish() }
        }
        grid = findViewById(R.id.grid)
        empty = findViewById(R.id.empty)
        ViewCompat.setOnApplyWindowInsetsListener(grid) { v, insets ->
            v.updatePadding(bottom = insets.getInsets(WindowInsetsCompat.Type.systemBars()).bottom + 12)
            insets
        }
        grid.layoutManager = GridLayoutManager(this, if (resources.configuration.screenWidthDp >= 600) 3 else 2)
        grid.adapter = Adapter()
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

    override fun onDestroy() {
        loader.shutdownNow()
        super.onDestroy()
    }

    private fun reload() {
        shots = Screenshots.list()
        empty.visibility = if (shots.isEmpty()) View.VISIBLE else View.GONE
        @Suppress("NotifyDataSetChanged") grid.adapter?.notifyDataSetChanged()
    }

    private class Holder(view: View) : RecyclerView.ViewHolder(view) {
        val thumb: ImageView = view.findViewById(R.id.thumb)
        val title: TextView = view.findViewById(R.id.title)
        val meta: TextView = view.findViewById(R.id.meta)
        var path: String? = null
    }

    private inner class Adapter : RecyclerView.Adapter<Holder>() {
        private val format = SimpleDateFormat("MM-dd HH:mm", Locale.getDefault())

        override fun onCreateViewHolder(parent: ViewGroup, viewType: Int) =
            Holder(LayoutInflater.from(parent.context).inflate(R.layout.item_screenshot, parent, false))

        override fun getItemCount() = shots.size

        override fun onBindViewHolder(holder: Holder, position: Int) {
            val shot = shots[position]
            holder.title.text = shot.title.ifBlank { shot.file.name }
            holder.meta.text = listOf(shot.from, format.format(Date(shot.time))).filter { it.isNotBlank() }.joinToString(" · ")
            holder.path = shot.file.path
            holder.thumb.setImageDrawable(null)
            holder.thumb.minimumHeight = (holder.itemView.resources.displayMetrics.density * 100).toInt()
            val path = shot.file.path
            loader.execute {
                val bitmap = try { Screenshots.thumbnail(shot.file, 480) } catch (e: Exception) { null }
                holder.thumb.post { if (holder.path == path) holder.thumb.setImageBitmap(bitmap) }
            }
            holder.itemView.setOnClickListener {
                startActivity(Intent(this@ScreenshotsActivity, ScreenshotViewActivity::class.java).putExtra("path", path))
            }
        }
    }
}
