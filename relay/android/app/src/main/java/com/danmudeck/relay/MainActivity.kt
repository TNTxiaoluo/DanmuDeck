package com.danmudeck.relay

import android.Manifest
import android.content.Intent
import android.content.pm.PackageManager
import android.os.Build
import android.os.Bundle
import android.view.LayoutInflater
import android.view.View
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.TextView
import androidx.activity.result.contract.ActivityResultContracts
import androidx.appcompat.app.AppCompatActivity
import androidx.core.content.ContextCompat
import androidx.core.view.ViewCompat
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.updatePadding
import androidx.core.widget.NestedScrollView
import com.google.android.material.button.MaterialButton
import com.google.android.material.dialog.MaterialAlertDialogBuilder
import com.google.android.material.materialswitch.MaterialSwitch
import com.google.android.material.snackbar.Snackbar

class MainActivity : AppCompatActivity() {
    private lateinit var statusTitle: TextView
    private lateinit var statusAddress: TextView
    private lateinit var statusDetail: TextView
    private lateinit var serviceSwitch: MaterialSwitch
    private lateinit var devices: LinearLayout
    private lateinit var devicesEmpty: TextView
    private lateinit var activity: TextView
    private val listener: () -> Unit = { render() }
    private val notificationPermission = registerForActivityResult(ActivityResultContracts.RequestPermission()) { }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        WindowCompat.setDecorFitsSystemWindows(window, false)
        setContentView(R.layout.activity_main)
        val scroll = findViewById<NestedScrollView>(R.id.scroll)
        ViewCompat.setOnApplyWindowInsetsListener(scroll) { v, insets ->
            v.updatePadding(bottom = insets.getInsets(WindowInsetsCompat.Type.systemBars()).bottom + 16)
            insets
        }
        statusTitle = findViewById(R.id.status_title)
        statusAddress = findViewById(R.id.status_address)
        statusDetail = findViewById(R.id.status_detail)
        serviceSwitch = findViewById(R.id.service_switch)
        devices = findViewById(R.id.devices)
        devicesEmpty = findViewById(R.id.devices_empty)
        activity = findViewById(R.id.activity)
        serviceSwitch.setOnCheckedChangeListener { button, checked ->
            if (!button.isPressed) return@setOnCheckedChangeListener
            if (checked) RelayService.start(this) else RelayService.stop(this)
        }
        findViewById<MaterialButton>(R.id.add_device).setOnClickListener { startActivity(Intent(this, PairActivity::class.java)) }
        findViewById<View>(R.id.screenshots_card).setOnClickListener { startActivity(Intent(this, ScreenshotsActivity::class.java)) }

        if (Build.VERSION.SDK_INT >= 33 &&
            ContextCompat.checkSelfPermission(this, Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED)
            notificationPermission.launch(Manifest.permission.POST_NOTIFICATIONS)
        if (Store.serviceEnabled && !RelayHub.running) RelayService.start(this)
        // First run: pair a console before anything else.
        if (savedInstanceState == null && Store.pairings().isEmpty() && !Store.welcomed) {
            Store.welcomed = true
            startActivity(Intent(this, PairActivity::class.java))
        }
    }

    override fun onStart() {
        super.onStart()
        RelayHub.addListener(listener)
        render()
    }

    override fun onStop() {
        RelayHub.removeListener(listener)
        super.onStop()
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        intent.getStringExtra("paired")?.let { Snackbar.make(devices, getString(R.string.pair_success, it), Snackbar.LENGTH_LONG).show() }
    }

    private fun render() {
        val running = RelayHub.running
        val target = RelayHub.target()
        serviceSwitch.isChecked = running
        statusTitle.setText(if (running) R.string.status_running else R.string.status_stopped)
        statusAddress.text = if (running) listOfNotNull(RelayHub.localIp?.let { "$it:${Protocol.WS_PORT}" }, RelayHub.failure).joinToString(" · ") else ""
        statusAddress.visibility = if (statusAddress.text.isNullOrEmpty()) View.GONE else View.VISIBLE
        statusDetail.text = when {
            !running -> getString(R.string.status_detail_stopped)
            target == null -> getString(R.string.status_detail_waiting)
            else -> getString(R.string.status_detail_online, target.name)
        }

        devices.removeAllViews()
        val list = Store.pairings()
        devicesEmpty.visibility = if (list.isEmpty()) View.VISIBLE else View.GONE
        val inflater = LayoutInflater.from(this)
        for (p in list) {
            val row = inflater.inflate(R.layout.item_device, devices, false)
            row.findViewById<ImageView>(R.id.icon).setImageResource(if (p.platform == "xbox") R.drawable.ic_console else R.drawable.ic_desktop)
            row.findViewById<TextView>(R.id.name).text = p.name
            val online = RelayHub.isOnline(p.deviceId)
            val kind = if (p.platform == "xbox") getString(R.string.pair_xbox) else getString(R.string.pair_windows)
            row.findViewById<TextView>(R.id.detail).text = listOfNotNull(kind,
                getString(if (online) R.string.device_online else R.string.device_offline),
                if (online && target?.deviceId == p.deviceId) getString(R.string.device_receiving) else null).joinToString(" · ")
            row.findViewById<MaterialButton>(R.id.remove).setOnClickListener {
                MaterialAlertDialogBuilder(this)
                    .setTitle(R.string.unpair)
                    .setMessage(getString(R.string.unpair_confirm, p.name))
                    .setNegativeButton(R.string.cancel, null)
                    .setPositiveButton(R.string.unpair) { _, _ -> RelayHub.unpair(p.deviceId) }
                    .show()
            }
            devices.addView(row)
        }
        val count = Screenshots.list().size
        findViewById<TextView>(R.id.screenshots_count).text = if (count == 0) getString(R.string.screenshots_none) else getString(R.string.screenshots_count, count)
        activity.text = RelayHub.recent(8).joinToString("\n").ifEmpty { getString(R.string.activity_empty) }
    }
}
