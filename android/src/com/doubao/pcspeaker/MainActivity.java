package com.doubao.pcspeaker;

import android.Manifest;
import android.app.Activity;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.graphics.Color;
import android.graphics.Typeface;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.text.method.ScrollingMovementMethod;
import android.util.TypedValue;
import android.view.Gravity;
import android.view.ViewGroup;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;

public class MainActivity extends Activity {
    private TextView statusView;
    private TextView logView;
    private final Handler handler = new Handler();

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);

        LinearLayout root = new LinearLayout(this);
        root.setOrientation(LinearLayout.VERTICAL);
        root.setPadding(50, 90, 50, 40);
        root.setBackgroundColor(Color.WHITE);

        TextView title = new TextView(this);
        title.setText("手机当音箱");
        title.setTextSize(28);
        title.setTextColor(Color.parseColor("#2E5B12"));
        root.addView(title);

        statusView = new TextView(this);
        statusView.setTextSize(18);
        statusView.setTextColor(Color.parseColor("#333333"));
        statusView.setPadding(0, 36, 0, 0);
        root.addView(statusView);

        TextView logTitle = new TextView(this);
        logTitle.setText("运行日志");
        logTitle.setTextSize(16);
        logTitle.setTextColor(Color.parseColor("#2E5B12"));
        logTitle.setPadding(0, 36, 0, 8);
        root.addView(logTitle);

        logView = new TextView(this);
        logView.setTextSize(TypedValue.COMPLEX_UNIT_SP, 12);
        logView.setTypeface(Typeface.MONOSPACE);
        logView.setTextColor(Color.parseColor("#444444"));
        logView.setBackgroundColor(Color.parseColor("#F5F5F5"));
        logView.setPadding(20, 16, 20, 16);
        logView.setMovementMethod(new ScrollingMovementMethod());
        logView.setTextIsSelectable(true);

        ScrollView scroll = new ScrollView(this);
        scroll.setBackgroundColor(Color.parseColor("#F5F5F5"));
        scroll.addView(logView, new ViewGroup.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT));
        LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, 0, 1f);
        lp.topMargin = 6;
        root.addView(scroll, lp);

        setContentView(root);

        if (Build.VERSION.SDK_INT >= 33 &&
                checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED) {
            requestPermissions(new String[]{Manifest.permission.POST_NOTIFICATIONS}, 1);
        }

        PcSpeakerService.addLog("打开界面");
        Intent i = new Intent(this, PcSpeakerService.class);
        if (Build.VERSION.SDK_INT >= 26) startForegroundService(i); else startService(i);

        handler.post(tick);
    }

    private final Runnable tick = new Runnable() {
        @Override
        public void run() {
            statusView.setText(PcSpeakerService.status + "\n" + PcSpeakerService.detail);
            String log = PcSpeakerService.getLog();
            if (!log.contentEquals(logView.getText())) {
                logView.setText(log);
                // 自动滚到底部，始终显示最新几行
                final ScrollView sv = (ScrollView) logView.getParent();
                if (sv != null) sv.post(new Runnable() {
                    @Override public void run() { sv.fullScroll(ScrollView.FOCUS_DOWN); }
                });
            }
            handler.postDelayed(this, 700);
        }
    };

    @Override
    protected void onDestroy() {
        handler.removeCallbacksAndMessages(null);
        super.onDestroy();
    }
}
