package com.colorvision.xcviewer;

import java.text.SimpleDateFormat;
import java.util.Date;
import java.util.Locale;
import java.util.TimeZone;

final class OperationsTimeFormat {
    private OperationsTimeFormat() {
    }

    static String clockTime(long milliseconds) {
        if (milliseconds <= 0) {
            return "未知";
        }
        return new SimpleDateFormat("HH:mm:ss", Locale.CHINA).format(new Date(milliseconds));
    }

    static String shortTime(String value) {
        if (value == null || value.isEmpty() || "null".equalsIgnoreCase(value)) {
            return "";
        }
        if (value.length() >= 19 && value.charAt(10) == 'T') {
            try {
                SimpleDateFormat parser = new SimpleDateFormat("yyyy-MM-dd'T'HH:mm:ss", Locale.ROOT);
                parser.setLenient(false);
                parser.setTimeZone(TimeZone.getTimeZone("UTC"));
                Date parsed = parser.parse(value.substring(0, 19));
                if (parsed != null) {
                    long utcMilliseconds = parsed.getTime() - resolveOffsetMinutes(value.substring(19)) * 60_000L;
                    SimpleDateFormat display = new SimpleDateFormat("MM-dd HH:mm", Locale.CHINA);
                    return display.format(new Date(utcMilliseconds));
                }
            } catch (Exception ignored) {
            }
            return value.substring(5, 16).replace('T', ' ');
        }
        return value.length() <= 24 ? value : value.substring(0, 24);
    }

    private static int resolveOffsetMinutes(String suffix) {
        if (suffix == null || suffix.isEmpty() || suffix.endsWith("Z")) {
            return 0;
        }
        int plus = suffix.lastIndexOf('+');
        int minus = suffix.lastIndexOf('-');
        int marker = Math.max(plus, minus);
        if (marker < 0 || suffix.length() < marker + 6) {
            return 0;
        }
        try {
            int hours = Integer.parseInt(suffix.substring(marker + 1, marker + 3));
            int minutes = Integer.parseInt(suffix.substring(marker + 4, marker + 6));
            int total = hours * 60 + minutes;
            return suffix.charAt(marker) == '-' ? -total : total;
        } catch (NumberFormatException ignored) {
            return 0;
        }
    }

    static String formatDuration(long seconds) {
        long hours = seconds / 3600;
        long minutes = (seconds % 3600) / 60;
        if (hours > 0) {
            return hours + " 小时 " + minutes + " 分钟";
        }
        return Math.max(1, minutes) + " 分钟";
    }
}
