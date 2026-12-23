package com.doubao.pcspeaker;

import android.Manifest;
import android.app.Activity;
import android.content.ClipData;
import android.content.ClipboardManager;
import android.content.Context;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.graphics.Color;
import android.graphics.Typeface;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.util.TypedValue;
import android.view.View;
import android.view.ViewGroup;
import android.widget.AbsListView;
import android.widget.AdapterView;
import android.widget.BaseAdapter;
import android.widget.LinearLayout;
import android.widget.ListView;
import android.widget.TextView;
import android.widget.Toast;

import java.util.ArrayList;
import java.util.List;

/**
 * 界面：标题 + 状态 + 运行日志列表。
 * 日志用 ListView 承载，每 700 ms 只拉取"上次之后新增的条目"，不再全量重设文本；
 * 只有列表停在底部时才自动跟随，用户往上翻不会被拽回去。
 */
public class MainActivity extends Activity {
    private TextView statusView;
    private ListView logView;
    private LogAdapter adapter;
    private final ArrayList<String> items = new ArrayList<>();
    /** items.get(0) 对应的日志序号，用于显示序号并与电脑端日志对齐。 */
    private long firstSeq = 0;
    /** 下一次要拉取的起始序号。 */
    private long nextSeq = 0;
    /** 列表是否停在底部（决定要不要自动滚到最新）。 */
    private boolean autoFollow = true;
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
        logTitle.setText("运行日志（长按某行可复制）");
        logTitle.setTextSize(16);
        logTitle.setTextColor(Color.parseColor("#2E5B12"));
        logTitle.setPadding(0, 36, 0, 8);
        root.addView(logTitle);

        adapter = new LogAdapter();
        logView = new ListView(this);
        logView.setAdapter(adapter);
        logView.setBackgroundColor(Color.parseColor("#F5F5F5"));
        logView.setDivider(null);
        logView.setDividerHeight(0);
        logView.setOnScrollListener(new AbsListView.OnScrollListener() {
            @Override
            public void onScrollStateChanged(AbsListView view, int scrollState) { }

            @Override
            public void onScroll(AbsListView view, int firstVisible, int visibleCount, int total) {
                if (total == 0) { autoFollow = true; return; }
                // 距离底部不足 2 行就认为用户在跟随
                autoFollow = firstVisible + visibleCount >= total - 2;
            }
        });
        logView.setOnItemLongClickListener(new AdapterView.OnItemLongClickListener() {
            @Override
            public boolean onItemLongClick(AdapterView<?> parent, View view, int position, long id) {
                ClipboardManager cm = (ClipboardManager) getSystemService(Context.CLIPBOARD_SERVICE);
                if (cm != null) {
                    cm.setPrimaryClip(ClipData.newPlainText("日志", items.get(position)));
                    Toast.makeText(MainActivity.this, "已复制该行", Toast.LENGTH_SHORT).show();
                }
                return true;
            }
        });

        LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, 0, 1f);
        lp.topMargin = 6;
        root.addView(logView, lp);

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
            syncLog();
            handler.postDelayed(this, 700);
        }
    };

    /** 增量拉取新日志；只增加条目，不重建已有条目。 */
    private void syncLog() {
        long seq = PcSpeakerService.getLogSeq();
        long base = Math.max(0, seq - PcSpeakerService.getLogCapacity());

        if (nextSeq < base) {
            // 服务端已经把这段覆盖掉了（App 后台太久），清空重来
            items.clear();
            nextSeq = base;
            firstSeq = base;
        } else if (items.isEmpty()) {
            firstSeq = nextSeq;
        }

        List<String> news = PcSpeakerService.getLogsSince(nextSeq);
        if (news.isEmpty()) return;

        items.addAll(news);
        nextSeq += news.size();
        adapter.notifyDataSetChanged();
        if (autoFollow) logView.setSelection(items.size() - 1);
    }

    private class LogAdapter extends BaseAdapter {
        @Override public int getCount() { return items.size(); }
        @Override public Object getItem(int position) { return items.get(position); }
        @Override public long getItemId(int position) { return firstSeq + position; }

        @Override
        public View getView(int position, View convertView, ViewGroup parent) {
            TextView tv;
            if (convertView instanceof TextView) {
                tv = (TextView) convertView;
            } else {
                tv = new TextView(MainActivity.this);
                tv.setTextSize(TypedValue.COMPLEX_UNIT_SP, 12);
                tv.setTypeface(Typeface.MONOSPACE);
                tv.setPadding(20, 6, 20, 6);
                tv.setLineSpacing(0, 1.15f);
            }
            String line = items.get(position);
            tv.setText("#" + (firstSeq + position) + "  " + line);
            tv.setTextColor(colorOf(line));
            return tv;
        }
    }

    /** 按内容给日志上色，一眼能看出有没有出事。 */
    private static int colorOf(String line) {
        if (line.contains("中断") || line.contains("失败") || line.contains("无效")) {
            return Color.parseColor("#C0392B");     // 红：异常
        }
        if (line.contains("排空") || line.contains("重连") || line.contains("回执")) {
            return Color.parseColor("#B9770E");     // 橙：需要留意
        }
        return Color.parseColor("#444444");
    }

    @Override
    protected void onDestroy() {
        handler.removeCallbacksAndMessages(null);
        super.onDestroy();
    }
}
