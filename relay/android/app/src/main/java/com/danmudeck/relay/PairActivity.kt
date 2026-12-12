package com.danmudeck.relay

import android.content.Intent
import android.os.Bundle
import android.text.Editable
import android.text.TextWatcher
import android.util.TypedValue
import android.view.Gravity
import android.view.View
import android.view.inputmethod.InputMethodManager
import android.widget.EditText
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.TextView
import androidx.activity.OnBackPressedCallback
import androidx.appcompat.app.AppCompatActivity
import androidx.core.view.ViewCompat
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.updatePadding
import androidx.core.widget.NestedScrollView
import com.google.android.material.appbar.MaterialToolbar
import com.google.android.material.button.MaterialButton
import com.google.android.material.progressindicator.CircularProgressIndicator

// First run / 添加设备: straight to the Xbox code step (the choice of Windows was dropped:
// 弹幕舱 for Windows needs no relay); type the 6-digit code the
// console shows in the middle of its screen.
class PairActivity : AppCompatActivity() {
    private lateinit var choose: View
    private lateinit var codeStep: View
    private lateinit var codeState: TextView
    private lateinit var codeHint: TextView
    private lateinit var codeError: TextView
    private lateinit var codeInput: EditText
    private lateinit var progress: CircularProgressIndicator
    private lateinit var digits: List<TextView>
    private var target: String? = null
    private var sent = false

    private val pairListener: (PairEvent) -> Unit = { e ->
        when (e) {
            is PairEvent.Candidates -> renderState()
            is PairEvent.Failed -> {
                sent = false
                codeError.text = if (e.left > 0) getString(R.string.pair_wrong, e.left) else getString(R.string.pair_reset)
                codeInput.setText("")
                renderState()
            }
            is PairEvent.Succeeded -> {
                target = null
                startActivity(Intent(this, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_CLEAR_TOP or Intent.FLAG_ACTIVITY_SINGLE_TOP)
                    .putExtra("paired", e.name))
                finish()
            }
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        WindowCompat.setDecorFitsSystemWindows(window, false)
        setContentView(R.layout.activity_pair)
        window.addFlags(android.view.WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        val scroll = findViewById<NestedScrollView>(R.id.scroll)
        ViewCompat.setOnApplyWindowInsetsListener(scroll) { v, insets ->
            val bottom = maxOf(insets.getInsets(WindowInsetsCompat.Type.systemBars()).bottom, insets.getInsets(WindowInsetsCompat.Type.ime()).bottom)
            v.updatePadding(bottom = bottom + 16)
            insets
        }
        findViewById<MaterialToolbar>(R.id.toolbar).apply {
            setNavigationIcon(androidx.appcompat.R.drawable.abc_ic_ab_back_material)
            setNavigationOnClickListener { onBackPressedDispatcher.onBackPressed() }
        }
        choose = findViewById(R.id.choose)
        codeStep = findViewById(R.id.code_step)
        codeState = findViewById(R.id.code_state)
        codeHint = findViewById(R.id.code_hint)
        codeError = findViewById(R.id.code_error)
        codeInput = findViewById(R.id.code_input)
        progress = findViewById(R.id.code_progress)
        buildDigits()
        findViewById<View>(R.id.choose_xbox).setOnClickListener { begin("xbox") }
        // 弹幕舱 for Windows receives casts directly; only Xbox pairs with the relay.
        findViewById<View>(R.id.choose_windows).visibility = View.GONE
        findViewById<MaterialButton>(R.id.code_back).setOnClickListener { back() }
        codeInput.addTextChangedListener(object : TextWatcher {
            override fun beforeTextChanged(s: CharSequence?, start: Int, count: Int, after: Int) {}
            override fun onTextChanged(s: CharSequence?, start: Int, before: Int, count: Int) {}
            override fun afterTextChanged(s: Editable?) {
                val code = s?.toString()?.filter { it.isDigit() } ?: ""
                renderDigits(code)
                if (code.length == 6 && !sent) submit(code)
            }
        })
        onBackPressedDispatcher.addCallback(this, object : OnBackPressedCallback(true) {
            override fun handleOnBackPressed() {
                if (codeStep.visibility == View.VISIBLE) back() else finish()
            }
        })
        if (!RelayHub.running) RelayService.start(this)
        if (target == null) begin("xbox")
    }

    override fun onStart() {
        super.onStart()
        RelayHub.addPairListener(pairListener)
        target?.let { if (RelayHub.pairingTarget != it) RelayHub.beginPairing(it) }
        renderState()
    }

    override fun onStop() {
        RelayHub.removePairListener(pairListener)
        super.onStop()
    }

    // Pairing stays open while the user looks at the TV; it ends when this page closes.
    override fun onDestroy() {
        if (!isChangingConfigurations) RelayHub.endPairing()
        super.onDestroy()
    }

    private fun buildDigits() {
        val row = findViewById<LinearLayout>(R.id.digits)
        val gap = TypedValue.applyDimension(TypedValue.COMPLEX_UNIT_DIP, 8f, resources.displayMetrics).toInt()
        digits = (0 until 6).map { i ->
            TextView(this).apply {
                gravity = Gravity.CENTER
                setBackgroundResource(R.drawable.bg_digit)
                setTextAppearance(com.google.android.material.R.style.TextAppearance_Material3_HeadlineLarge)
                layoutParams = LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.MATCH_PARENT, 1f).apply {
                    if (i > 0) marginStart = gap
                }
                row.addView(this)
            }
        }
    }

    private fun renderDigits(code: String) {
        for ((i, d) in digits.withIndex()) {
            d.text = code.getOrNull(i)?.toString() ?: ""
            d.isSelected = i == code.length.coerceAtMost(5)
        }
    }

    private fun begin(kind: String) {
        target = kind
        sent = false
        val label = getString(if (kind == "xbox") R.string.pair_xbox else R.string.pair_windows)
        findViewById<ImageView>(R.id.code_icon).setImageResource(if (kind == "xbox") R.drawable.ic_console else R.drawable.ic_desktop)
        codeHint.text = getString(R.string.pair_code_hint, " $label ")
        // Retail Xbox may not see the multicast: it scans the subnet, and the IP is the manual fallback.
        if (kind == "xbox") codeHint.append("\n" + getString(R.string.pair_ip_hint, RelayHub.localIp ?: NvaReceiver.localIp() ?: "-", Protocol.WS_PORT))
        codeError.text = ""
        codeInput.setText("")
        choose.visibility = View.GONE
        codeStep.visibility = View.VISIBLE
        RelayHub.beginPairing(kind)
        renderState()
        codeInput.requestFocus()
        codeInput.post { getSystemService(InputMethodManager::class.java).showSoftInput(codeInput, InputMethodManager.SHOW_IMPLICIT) }
    }

    private fun back() {
        target = null
        RelayHub.endPairing()
        getSystemService(InputMethodManager::class.java).hideSoftInputFromWindow(codeInput.windowToken, 0)
        finish()
    }

    private fun renderState() {
        val kind = target ?: return
        val count = RelayHub.pairingCandidates()
        val label = getString(if (kind == "xbox") R.string.pair_xbox else R.string.pair_windows)
        codeState.text = if (count == 0) getString(R.string.pair_waiting, " $label ") else getString(R.string.pair_found, count)
        progress.visibility = if (count == 0 || sent) View.VISIBLE else View.INVISIBLE
    }

    private fun submit(code: String) {
        if (RelayHub.pairingCandidates() == 0) return
        sent = true
        codeError.text = ""
        RelayHub.submitCode(code)
        renderState()
    }
}
