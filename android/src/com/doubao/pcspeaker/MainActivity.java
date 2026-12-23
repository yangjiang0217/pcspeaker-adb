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
import android.view.Gravity;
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
 * 界面：标题 + 状态 + 统计表 + 事件日志。
 *
 * 统计表：固定表头，每 10 秒一行，字段分列对齐（时间/已接收/速率/积压/上限/偏差/欠载/峰值），
 * 不再每行重复"缓冲积压""供数偏差"这些字样。
 *
 * 事件日志：连接、断开、排空、起播这类一次性事件，保持文本行。
 *
 * 两个列表都只按序号拉取新增条目，不做全量重设；事件列表只在停在底部时自动跟随。
 */
public class MainActivity extends Activity {
    /** 统计表的列宽权重，表头与数据行共用以保证对齐。 */
    private static final float[] STAT_WEIGHTS = {2.5f, 1.5f, 1.5f, 2.0f, 1.6f, 1.1f, 1.4f};
    private static final String[] STAT_TITLES = {"时间", "收MB", "KB/s", "积压/上限", "偏差", "欠载", "峰值"};

    private TextView statusView;
    private ListView statView;
    private ListView logView;
    private StatAdapter statAdapter;
    private EventAdapter eventAdapter;

    private final ArrayList<String[]> stats = new ArrayList<>();
    private final ArrayList<String> events = new ArrayList<>();

    private long statFirstSeq = 0;
    private long statNextSeq = 0;
    private long eventNextSeq = 0;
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
        title.setTextSize(26);
        title.setTypeface(Typeface.MONOSPACE, Typeface.BOLD);
        title.setTextColor(Color.parseColor("#2E5B12"));
        root.addView(title);

        statusView = new TextView(this);
        statusView.setTextSize(16);
        statusView.setTypeface(Typeface.MONOSPACE);
        statusView.setTextColor(Color.parseColor("#333333"));
        statusView.setPadding(0, 36, 0, 0);
        root.addView(statusView);

        // ── 统计表：表头固定，数据行滚动 ──
        TextView statTitle = new TextView(this);
        statTitle.setText("传输统计（每 10 秒一行，长按可复制该行）");
        statTitle.setTextSize(14);
        statTitle.setTypeface(Typeface.MONOSPACE);
        statTitle.setTextColor(Color.parseColor("#2E5B12"));
        statTitle.setPadding(0, 30, 0, 6);
        root.addView(statTitle);

        View header = buildStatRow(STAT_TITLES, true);
        header.setBackgroundColor(Color.parseColor("#E8E8E8"));
        root.addView(header, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT));

        statAdapter = new StatAdapter();
        statView = new ListView(this);
        statView.setAdapter(statAdapter);
        statView.setBackgroundColor(Color.parseColor("#F5F5F5"));
        statView.setDivider(null);
        statView.setDividerHeight(0);
        statView.setOnItemLongClickListener(new AdapterView.OnItemLongClickListener() {
            @Override
            public boolean onItemLongClick(AdapterView<?> parent, View view, int position, long id) {
                String[] r = stats.get(position);
                StringBuilder sb = new StringBuilder();
                for (int i = 0; i < STAT_TITLES.length; i++) {
                    if (i > 0) sb.append("  ");
                    sb.append(STAT_TITLES[i]).append('=').append(r[i]);
                }
                copy(sb.toString());
                return true;
            }
        });
        // 统计表固定 7 行高度：数据少时不留大片空白，多了就在框内滚动
        int rowH = (int) (getResources().getDisplayMetrics().density * 21);
        LinearLayout.LayoutParams statLp = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, rowH * 7);
        statLp.topMargin = 2;
        root.addView(statView, statLp);

        // ── 事件日志 ──
        TextView logTitle = new TextView(this);
        logTitle.setText("事件日志（长按可复制该行）");
        logTitle.setTextSize(14);
        logTitle.setTypeface(Typeface.MONOSPACE);
        logTitle.setTextColor(Color.parseColor("#2E5B12"));
        logTitle.setPadding(0, 30, 0, 6);
        root.addView(logTitle);

        eventAdapter = new EventAdapter();
        logView = new ListView(this);
        logView.setAdapter(eventAdapter);
        logView.setBackgroundColor(Color.parseColor("#F5F5F5"));
        logView.setDivider(null);
        logView.setDividerHeight(0);
        logView.setOnScrollListener(new AbsListView.OnScrollListener() {
            @Override
            public void onScrollStateChanged(AbsListView view, int scrollState) { }

            @Override
            public void onScroll(AbsListView view, int firstVisible, int visibleCount, int total) {
                if (total == 0) { autoFollow = true; return; }
                autoFollow = firstVisible + visibleCount >= total - 2;
            }
        });
        logView.setOnItemLongClickListener(new AdapterView.OnItemLongClickListener() {
            @Override
            public boolean onItemLongClick(AdapterView<?> parent, View view, int position, long id) {
                copy(events.get(position));
                return true;
            }
        });
        LinearLayout.LayoutParams logLp = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, 0, 1f);
        logLp.topMargin = 2;
        root.addView(logView, logLp);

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

    /** 建一行统计：表头与数据行共用同一套列宽权重。 */
    private View buildStatRow(String[] cells, boolean isHeader) {
        LinearLayout row = new LinearLayout(this);
        row.setOrientation(LinearLayout.HORIZONTAL);
        row.setPadding(14, 4, 14, 4);
        for (int i = 0; i < STAT_WEIGHTS.length; i++) {
            TextView cell = new TextView(this);
            cell.setText(cells != null && i < cells.length ? cells[i] : "");
            cell.setTextSize(TypedValue.COMPLEX_UNIT_SP, 10);
            cell.setTypeface(Typeface.MONOSPACE);
            cell.setGravity(i == 0 ? Gravity.START : Gravity.END);
            cell.setSingleLine(true);
            cell.setTextColor(isHeader ? Color.parseColor("#333333") : Color.parseColor("#444444"));
            LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(0,
                    ViewGroup.LayoutParams.WRAP_CONTENT, STAT_WEIGHTS[i]);
            row.addView(cell, lp);
        }
        return row;
    }

    private void copy(String text) {
        ClipboardManager cm = (ClipboardManager) getSystemService(Context.CLIPBOARD_SERVICE);
        if (cm != null) {
            cm.setPrimaryClip(ClipData.newPlainText("日志", text));
            Toast.makeText(this, "已复制", Toast.LENGTH_SHORT).show();
        }
    }

    private final Runnable tick = new Runnable() {
        @Override
        public void run() {
            statusView.setText(PcSpeakerService.status + "\n" + PcSpeakerService.detail);
            syncStats();
            syncEvents();
            handler.postDelayed(this, 700);
        }
    };

    /** 只追加新增的统计数据行。 */
    private void syncStats() {
        long seq = PcSpeakerService.getStatSeq();
        long base = Math.max(0, seq - PcSpeakerService.getStatCapacity());
        if (statNextSeq < base) {
            stats.clear();
            statNextSeq = base;
            statFirstSeq = base;
        } else if (stats.isEmpty()) {
            statFirstSeq = statNextSeq;
        }
        List<String[]> news = PcSpeakerService.getStatsSince(statNextSeq);
        if (news.isEmpty()) return;
        stats.addAll(news);
        statNextSeq += news.size();
        statAdapter.notifyDataSetChanged();
        statView.setSelection(stats.size() - 1);   // 统计表永远跟最新
    }

    /** 只追加新增的事件行；列表停在底部才自动跟随。 */
    private void syncEvents() {
        long seq = PcSpeakerService.getLogSeq();
        long base = Math.max(0, seq - PcSpeakerService.getLogCapacity());
        if (eventNextSeq < base) {
            events.clear();
            eventNextSeq = base;
        }
        List<String> news = PcSpeakerService.getLogsSince(eventNextSeq);
        if (news.isEmpty()) return;
        events.addAll(news);
        eventNextSeq += news.size();
        eventAdapter.notifyDataSetChanged();
        if (autoFollow) logView.setSelection(events.size() - 1);
    }

    private class StatAdapter extends BaseAdapter {
        @Override public int getCount() { return stats.size(); }
        @Override public Object getItem(int position) { return stats.get(position); }
        @Override public long getItemId(int position) { return statFirstSeq + position; }

        @Override
        public View getView(int position, View convertView, ViewGroup parent) {
            String[] row = stats.get(position);
            LinearLayout v;
            if (convertView instanceof LinearLayout) {
                v = (LinearLayout) convertView;
            } else {
                v = (LinearLayout) buildStatRow(null, false);
            }
            for (int i = 0; i < STAT_WEIGHTS.length; i++) {
                TextView cell = (TextView) v.getChildAt(i);
                cell.setText(row[i]);
                // 欠载一列只要涨了就标红，一眼能看出来
                if (i == 5) {
                    boolean bad = position > 0 && !row[5].equals(stats.get(position - 1)[5]);
                    cell.setTextColor(bad ? Color.parseColor("#C0392B") : Color.parseColor("#444444"));
                }
            }
            return v;
        }
    }

    private class EventAdapter extends BaseAdapter {
        @Override public int getCount() { return events.size(); }
        @Override public Object getItem(int position) { return events.get(position); }
        @Override public long getItemId(int position) { return position; }

        @Override
        public View getView(int position, View convertView, ViewGroup parent) {
            TextView tv;
            if (convertView instanceof TextView) {
                tv = (TextView) convertView;
            } else {
                tv = new TextView(MainActivity.this);
                tv.setTextSize(TypedValue.COMPLEX_UNIT_SP, 11);
                tv.setTypeface(Typeface.MONOSPACE);
                tv.setPadding(14, 5, 14, 5);
            }
            String line = events.get(position);
            tv.setText(line);
            tv.setTextColor(colorOf(line));
            return tv;
        }
    }

    /** 按内容给事件上色，一眼能看出有没有出事。 */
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
