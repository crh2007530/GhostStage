package com.ghoststage.mobile

import android.annotation.SuppressLint
import android.content.ClipboardManager
import android.content.Context
import android.content.SharedPreferences
import android.graphics.Bitmap
import android.graphics.Color
import android.graphics.Typeface
import android.graphics.drawable.GradientDrawable
import android.net.Uri
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.text.Editable
import android.text.InputType
import android.text.TextWatcher
import android.util.TypedValue
import android.view.Gravity
import android.view.View
import android.view.ViewGroup
import android.webkit.WebChromeClient
import android.webkit.WebResourceError
import android.webkit.WebResourceRequest
import android.webkit.WebSettings
import android.webkit.WebView
import android.webkit.WebViewClient
import android.widget.Button
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.TextView
import android.widget.Toast
import androidx.activity.OnBackPressedCallback
import androidx.appcompat.app.AlertDialog
import androidx.appcompat.app.AppCompatActivity
import org.json.JSONObject
import java.net.HttpURLConnection
import java.net.URL
import java.util.concurrent.Executors

class MainActivity : AppCompatActivity() {

    private companion object {
        const val PREFS_NAME = "ghoststage_mobile_prefs"
        const val KEY_LAN_URL = "lan_url"
        const val KEY_PUBLIC_URL = "public_url"
        const val KEY_TOKEN = "token"
        const val LAN_PROBE_TIMEOUT_MS = 900
    }

    private lateinit var prefs: SharedPreferences
    private lateinit var routeBadge: TextView
    private lateinit var webView: WebView

    private val mainHandler = Handler(Looper.getMainLooper())
    private val probeExecutor = Executors.newSingleThreadExecutor()

    private var activeToken: String = ""
    private var activeRouteLabel: String = "⏳ 探测中..."

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        prefs = getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)

        buildUi()
        configureWebView()
        registerBackHandler()

        val lanUrl = prefs.getString(KEY_LAN_URL, "").orEmpty().trim()
        val publicUrl = prefs.getString(KEY_PUBLIC_URL, "").orEmpty().trim()
        if (lanUrl.isEmpty() && publicUrl.isEmpty()) {
            setRouteBadge("⚠️ 未配置线路", Color.parseColor("#D29922"))
            showSettingsDialog()
        } else {
            connectWithAutoFailover()
        }
    }

    override fun onDestroy() {
        probeExecutor.shutdownNow()
        webView.stopLoading()
        webView.destroy()
        super.onDestroy()
    }

    private fun buildUi() {
        val root = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setBackgroundColor(Color.parseColor("#0D1117"))
            layoutParams = ViewGroup.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT,
                ViewGroup.LayoutParams.MATCH_PARENT
            )
        }

        // Compact native top bar
        val topBar = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
            setBackgroundColor(Color.parseColor("#161B22"))
            setPadding(dp(10), dp(6), dp(10), dp(6))
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT
            )
        }

        routeBadge = TextView(this).apply {
            text = "⏳ 探测中..."
            textSize = 12f
            setTypeface(typeface, Typeface.BOLD)
            setTextColor(Color.parseColor("#E6EDF3"))
            setPadding(dp(10), dp(5), dp(10), dp(5))
            background = pillDrawable(Color.parseColor("#21262D"), Color.parseColor("#30363D"))
            layoutParams = LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f).apply {
                marginEnd = dp(8)
            }
        }

        val settingsBtn = createBarButton("⚙️ 线路设置") {
            showSettingsDialog()
        }

        val refreshBtn = createBarButton("🔄 刷新") {
            connectWithAutoFailover()
        }.apply {
            val lp = layoutParams as LinearLayout.LayoutParams
            lp.marginStart = dp(6)
            layoutParams = lp
        }

        topBar.addView(routeBadge)
        topBar.addView(settingsBtn)
        topBar.addView(refreshBtn)

        val divider = View(this).apply {
            setBackgroundColor(Color.parseColor("#30363D"))
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                dp(1)
            )
        }

        webView = WebView(this).apply {
            setBackgroundColor(Color.parseColor("#0D1117"))
            setLayerType(View.LAYER_TYPE_HARDWARE, null)
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                0,
                1f
            )
        }

        root.addView(topBar)
        root.addView(divider)
        root.addView(webView)
        setContentView(root)
    }

    private fun createBarButton(label: String, onClick: () -> Unit): Button {
        return Button(this).apply {
            text = label
            textSize = 12f
            isAllCaps = false
            setTextColor(Color.parseColor("#E6EDF3"))
            setPadding(dp(10), dp(4), dp(10), dp(4))
            minHeight = 0
            minimumHeight = 0
            minWidth = 0
            minimumWidth = 0
            background = pillDrawable(Color.parseColor("#21262D"), Color.parseColor("#30363D"))
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.WRAP_CONTENT,
                LinearLayout.LayoutParams.WRAP_CONTENT
            )
            setOnClickListener { onClick() }
        }
    }

    @SuppressLint("SetJavaScriptEnabled")
    private fun configureWebView() {
        webView.settings.apply {
            javaScriptEnabled = true
            domStorageEnabled = true
            databaseEnabled = true
            useWideViewPort = true
            loadWithOverviewMode = true
            mixedContentMode = WebSettings.MIXED_CONTENT_COMPATIBILITY_MODE
            cacheMode = WebSettings.LOAD_DEFAULT
        }

        webView.webChromeClient = WebChromeClient()
        webView.webViewClient = object : WebViewClient() {
            override fun onPageStarted(view: WebView?, url: String?, favicon: Bitmap?) {
                super.onPageStarted(view, url, favicon)
                injectMobileToken(view)
            }

            override fun onPageFinished(view: WebView?, url: String?) {
                super.onPageFinished(view, url)
                injectMobileToken(view)
            }

            override fun onReceivedError(
                view: WebView?,
                request: WebResourceRequest?,
                error: WebResourceError?
            ) {
                super.onReceivedError(view, request, error)
                if (request?.isForMainFrame == true) {
                    setRouteBadge("⚠️ 连接失败 (${error?.errorCode ?: -1})", Color.parseColor("#F85149"))
                }
            }
        }
    }

    private fun injectMobileToken(view: WebView?) {
        val token = activeToken
        if (token.isEmpty() || view == null) return
        val quoted = JSONObject.quote(token)
        val js = "try { sessionStorage.setItem('gs_mobile_token', $quoted); } catch(e) {}"
        view.evaluateJavascript(js, null)
    }

    private fun registerBackHandler() {
        onBackPressedDispatcher.addCallback(this, object : OnBackPressedCallback(true) {
            override fun handleOnBackPressed() {
                if (webView.canGoBack()) {
                    webView.goBack()
                } else {
                    isEnabled = false
                    onBackPressedDispatcher.onBackPressed()
                }
            }
        })
    }

    private fun connectWithAutoFailover() {
        val lanUrl = normalizeBaseUrl(prefs.getString(KEY_LAN_URL, "").orEmpty())
        val publicUrl = normalizeBaseUrl(prefs.getString(KEY_PUBLIC_URL, "").orEmpty())
        activeToken = prefs.getString(KEY_TOKEN, "").orEmpty().trim()

        if (lanUrl.isEmpty() && publicUrl.isEmpty()) {
            setRouteBadge("⚠️ 未配置线路", Color.parseColor("#D29922"))
            Toast.makeText(this, "请先粘贴或配置 GhostStage 线路", Toast.LENGTH_SHORT).show()
            return
        }

        if (lanUrl.isEmpty()) {
            loadTargetUrl(publicUrl, "🌐 5G公网加密", Color.parseColor("#58A6FF"))
            return
        }

        setRouteBadge("⏳ 探测局域网...", Color.parseColor("#8B949E"))
        probeExecutor.execute {
            val lanReachable = probeUrl(lanUrl, LAN_PROBE_TIMEOUT_MS)
            mainHandler.post {
                if (isFinishing || isDestroyed) return@post
                if (lanReachable) {
                    loadTargetUrl(lanUrl, "⚡ 局域网直连", Color.parseColor("#3FB950"))
                } else if (publicUrl.isNotEmpty()) {
                    loadTargetUrl(publicUrl, "🌐 5G公网加密", Color.parseColor("#58A6FF"))
                } else {
                    setRouteBadge("⚠️ 局域网不可达", Color.parseColor("#F85149"))
                    Toast.makeText(
                        this,
                        "局域网 900ms 探测超时，且未配置公网备用线路",
                        Toast.LENGTH_LONG
                    ).show()
                }
            }
        }
    }

    private fun probeUrl(baseUrl: String, timeoutMs: Int): Boolean {
        var conn: HttpURLConnection? = null
        return try {
            val url = URL(baseUrl)
            conn = (url.openConnection() as HttpURLConnection).apply {
                connectTimeout = timeoutMs
                readTimeout = timeoutMs
                requestMethod = "GET"
                instanceFollowRedirects = false
            }
            val code = conn.responseCode
            code in 200..499
        } catch (_: Exception) {
            false
        } finally {
            conn?.disconnect()
        }
    }

    private fun loadTargetUrl(baseUrl: String, label: String, color: Int) {
        activeRouteLabel = label
        setRouteBadge(label, color)
        val finalUrl = if (activeToken.isNotEmpty()) {
            "$baseUrl/#token=${Uri.encode(activeToken)}"
        } else {
            baseUrl
        }
        webView.loadUrl(finalUrl)
    }

    private fun setRouteBadge(text: String, accentColor: Int) {
        routeBadge.text = text
        routeBadge.setTextColor(accentColor)
    }

    private fun showSettingsDialog() {
        val container = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(dp(18), dp(14), dp(18), dp(8))
        }

        val hintLabel = TextView(this).apply {
            text = "粘贴 GhostStage 配对链接（自动识别局域网 / 5G 公网与 Token）："
            textSize = 13f
            setTextColor(Color.parseColor("#8B949E"))
        }

        val smartPasteInput = createInputField(
            hint = "粘贴 http://10.x.x.x:18924/#token=... 或 https://xxx.trycloudflare.com/#token=...",
            initial = ""
        )

        val pasteBtn = Button(this).apply {
            text = "📋 从剪贴板一键粘贴并识别"
            textSize = 12f
            isAllCaps = false
            setTextColor(Color.parseColor("#58A6FF"))
            background = pillDrawable(Color.parseColor("#161B22"), Color.parseColor("#30363D"))
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT
            ).apply {
                topMargin = dp(6)
                bottomMargin = dp(12)
            }
        }

        val lanLabel = fieldLabel("⚡ 局域网直连地址 (LAN)")
        val lanInput = createInputField(
            hint = "http://192.168.1.x:18924",
            initial = prefs.getString(KEY_LAN_URL, "").orEmpty()
        )

        val publicLabel = fieldLabel("🌐 5G 公网加密地址 (HTTPS)")
        val publicInput = createInputField(
            hint = "https://xxx.trycloudflare.com",
            initial = prefs.getString(KEY_PUBLIC_URL, "").orEmpty()
        )

        val tokenLabel = fieldLabel("🔑 访问令牌 (Token)")
        val tokenInput = createInputField(
            hint = "自动从 #token= 提取，也可手动填写",
            initial = prefs.getString(KEY_TOKEN, "").orEmpty(),
            isPassword = false
        )

        fun applySmartLink(raw: String) {
            val parsed = parsePairingLink(raw) ?: return
            if (parsed.isLan) {
                lanInput.setText(parsed.baseUrl)
            } else {
                publicInput.setText(parsed.baseUrl)
            }
            if (parsed.token.isNotEmpty()) {
                tokenInput.setText(parsed.token)
            }
        }

        smartPasteInput.addTextChangedListener(object : TextWatcher {
            override fun beforeTextChanged(s: CharSequence?, start: Int, count: Int, after: Int) {}
            override fun onTextChanged(s: CharSequence?, start: Int, before: Int, count: Int) {}
            override fun afterTextChanged(s: Editable?) {
                val text = s?.toString()?.trim().orEmpty()
                if (text.startsWith("http://") || text.startsWith("https://")) {
                    applySmartLink(text)
                }
            }
        })

        pasteBtn.setOnClickListener {
            val clipboard = getSystemService(Context.CLIPBOARD_SERVICE) as? ClipboardManager
            val clipText = clipboard?.primaryClip?.getItemAt(0)?.text?.toString()?.trim().orEmpty()
            if (clipText.isEmpty()) {
                Toast.makeText(this, "剪贴板为空", Toast.LENGTH_SHORT).show()
            } else {
                smartPasteInput.setText(clipText)
                val parsed = parsePairingLink(clipText)
                if (parsed != null) {
                    Toast.makeText(
                        this,
                        if (parsed.isLan) "已识别局域网线路与 Token" else "已识别公网线路与 Token",
                        Toast.LENGTH_SHORT
                    ).show()
                } else {
                    Toast.makeText(this, "未识别为有效的 http/https 配对链接", Toast.LENGTH_SHORT).show()
                }
            }
        }

        container.addView(hintLabel)
        container.addView(smartPasteInput)
        container.addView(pasteBtn)
        container.addView(lanLabel)
        container.addView(lanInput)
        container.addView(publicLabel)
        container.addView(publicInput)
        container.addView(tokenLabel)
        container.addView(tokenInput)

        val scroll = ScrollView(this).apply {
            addView(container)
        }

        AlertDialog.Builder(this)
            .setTitle("⚙️ GhostStage 线路与配对设置")
            .setView(scroll)
            .setPositiveButton("保存并连接") { _, _ ->
                val lan = normalizeBaseUrl(lanInput.text.toString())
                val pub = normalizeBaseUrl(publicInput.text.toString())
                val tok = tokenInput.text.toString().trim()
                prefs.edit()
                    .putString(KEY_LAN_URL, lan)
                    .putString(KEY_PUBLIC_URL, pub)
                    .putString(KEY_TOKEN, tok)
                    .apply()
                connectWithAutoFailover()
            }
            .setNegativeButton("取消", null)
            .show()
    }

    private data class ParsedLink(val baseUrl: String, val token: String, val isLan: Boolean)

    private fun parsePairingLink(raw: String): ParsedLink? {
        val trimmed = raw.trim()
        if (!trimmed.startsWith("http://") && !trimmed.startsWith("https://")) return null
        val uri = try {
            Uri.parse(trimmed)
        } catch (_: Exception) {
            return null
        }
        val scheme = uri.scheme ?: return null
        val host = uri.host ?: return null
        val portPart = if (uri.port != -1) ":${uri.port}" else ""
        val baseUrl = "$scheme://$host$portPart"

        var token = ""
        val fragment = uri.fragment.orEmpty()
        if (fragment.contains("token=")) {
            token = fragment.substringAfter("token=").substringBefore("&").trim()
        } else {
            val queryToken = uri.getQueryParameter("token")
            if (!queryToken.isNullOrBlank()) {
                token = queryToken.trim()
            }
        }

        val isLan = isLanHost(scheme, host)
        return ParsedLink(baseUrl, Uri.decode(token), isLan)
    }

    private fun isLanHost(scheme: String, host: String): Boolean {
        val lower = host.lowercase()
        if (lower == "localhost" || lower == "127.0.0.1" || lower.endsWith(".local")) return true
        if (lower.startsWith("10.") || lower.startsWith("192.168.")) return true
        if (lower.startsWith("172.")) {
            val second = lower.removePrefix("172.").substringBefore(".").toIntOrNull()
            if (second != null && second in 16..31) return true
        }
        if (scheme.equals("http", ignoreCase = true) && !lower.contains("trycloudflare") && !lower.contains("ts.net")) {
            return true
        }
        return false
    }

    private fun normalizeBaseUrl(raw: String): String {
        return raw.trim().trimEnd('/')
    }

    private fun fieldLabel(text: String): TextView {
        return TextView(this).apply {
            this.text = text
            textSize = 12f
            setTypeface(typeface, Typeface.BOLD)
            setTextColor(Color.parseColor("#E6EDF3"))
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT
            ).apply {
                topMargin = dp(8)
                bottomMargin = dp(4)
            }
        }
    }

    private fun createInputField(
        hint: String,
        initial: String,
        isPassword: Boolean = false
    ): EditText {
        return EditText(this).apply {
            this.hint = hint
            setText(initial)
            textSize = 13f
            setTextColor(Color.parseColor("#E6EDF3"))
            setHintTextColor(Color.parseColor("#6E7681"))
            setSingleLine(true)
            if (isPassword) {
                inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_PASSWORD
            } else {
                inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_URI
            }
            setPadding(dp(10), dp(8), dp(10), dp(8))
            background = pillDrawable(Color.parseColor("#0D1117"), Color.parseColor("#30363D"))
        }
    }

    private fun pillDrawable(fillColor: Int, strokeColor: Int): GradientDrawable {
        return GradientDrawable().apply {
            shape = GradientDrawable.RECTANGLE
            cornerRadius = dp(8).toFloat()
            setColor(fillColor)
            setStroke(dp(1), strokeColor)
        }
    }

    private fun dp(value: Int): Int {
        return TypedValue.applyDimension(
            TypedValue.COMPLEX_UNIT_DIP,
            value.toFloat(),
            resources.displayMetrics
        ).toInt()
    }
}
