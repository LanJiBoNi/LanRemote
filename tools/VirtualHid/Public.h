/* LanRemote 虚拟 HID 键鼠设备 —— 用户态 / 内核态共用定义
 *
 * 设备是一个复合 HID（一台设备、三个 Top-Level Collection），报文布局对齐
 * 主流远控（网易 GameViewer 的 uuycinput.sys）的做法：
 *   Report ID 1  键盘      9 字节：修饰键 + 保留 + 6 个 usage
 *   Report ID 2  相对鼠标  8 字节：按键 + int16 dx/dy + int8 滚轮 + int8 横向滚轮
 *   Report ID 3  绝对鼠标  8 字节：按键 + uint16 x/y(0..32767) + int8 滚轮 + int8 横向滚轮
 * 绝对鼠标比 GameViewer 多两字节滚轮：这样"桌面模式"整条链路都走同一台设备，
 * 不会出现相对设备报"按键抬起"把绝对设备按住的键顶掉的情况。
 */
#pragma once

#define LANREMOTE_VHID_DEVICE_TYPE 0x8000
#define LANREMOTE_VHID_DEVICE_NAME L"\\Device\\LanRemoteVhid"
#define LANREMOTE_VHID_SYMLINK     L"\\DosDevices\\LanRemoteVhid"

/* 用户态上报一条报文：控制码走 DeviceIoControl，也可以直接 WriteFile 原始报文 */
#define IOCTL_LANREMOTE_VHID_SUBMIT \
    CTL_CODE(LANREMOTE_VHID_DEVICE_TYPE, 0x800, METHOD_BUFFERED, FILE_ANY_ACCESS)

/* 读统计：已提交 / 掉队 / 合并 / 队列深度 / 是否空闲 */
#define IOCTL_LANREMOTE_VHID_STATS \
    CTL_CODE(LANREMOTE_VHID_DEVICE_TYPE, 0x801, METHOD_BUFFERED, FILE_ANY_ACCESS)

#define LANREMOTE_VHID_REPORT_ID_KEYBOARD  1
#define LANREMOTE_VHID_REPORT_ID_MOUSE     2
#define LANREMOTE_VHID_REPORT_ID_MOUSE_ABS 3

/* 报文总长度（含 Report ID 字节） */
#define LANREMOTE_VHID_LEN_KEYBOARD  9
#define LANREMOTE_VHID_LEN_MOUSE     8
#define LANREMOTE_VHID_LEN_MOUSE_ABS 8

/* 按键位（Report ID 2 / 3 的 Byte1） */
#define LANREMOTE_VHID_BTN_LEFT   0x01
#define LANREMOTE_VHID_BTN_RIGHT  0x02
#define LANREMOTE_VHID_BTN_MIDDLE 0x04
#define LANREMOTE_VHID_BTN_X1     0x08
#define LANREMOTE_VHID_BTN_X2     0x10

/* IOCTL_SUBMIT 的入参：报文放在 Data 里，Length 是 Data 的有效字节数（不含 ReportId） */
typedef struct _LANREMOTE_VHID_REPORT {
    UCHAR ReportId;
    UCHAR Length;
    UCHAR Data[62];
} LANREMOTE_VHID_REPORT, *PLANREMOTE_VHID_REPORT;

typedef struct _LANREMOTE_VHID_STATS {
    ULONG Submitted;   /* 成功交给 VhfReadReportSubmit 的条数 */
    ULONG Dropped;     /* 队列满 / 提交失败的条数 */
    ULONG Merged;      /* 相对位移被合并的条数 */
    ULONG Queued;      /* 当前排队条数 */
    ULONG Ready;       /* 1 = 设备正等着取报文 */
} LANREMOTE_VHID_STATS, *PLANREMOTE_VHID_STATS;

/* 键盘报文（Data 部分，8 字节） */
typedef struct _LANREMOTE_KBD_REPORT {
    UCHAR Modifiers;
    UCHAR Reserved;
    UCHAR Keys[6];
} LANREMOTE_KBD_REPORT, *PLANREMOTE_KBD_REPORT;

/* 相对鼠标报文（Data 部分，7 字节），X/Y 为 int16，滚轮单位是"格"（1 = 120） */
typedef struct _LANREMOTE_MOUSE_REPORT {
    UCHAR Buttons;
    SHORT X;
    SHORT Y;
    CHAR  Wheel;
    CHAR  HWheel;
} LANREMOTE_MOUSE_REPORT, *PLANREMOTE_MOUSE_REPORT;

/* 绝对鼠标报文（Data 部分，7 字节），X/Y 为 0..32767 */
typedef struct _LANREMOTE_MOUSE_ABS_REPORT {
    UCHAR Buttons;
    USHORT X;
    USHORT Y;
    CHAR  Wheel;
    CHAR  HWheel;
} LANREMOTE_MOUSE_ABS_REPORT, *PLANREMOTE_MOUSE_ABS_REPORT;