/* LanRemote 虚拟 HID 键鼠驱动（KMDF + Virtual HID Framework）
 *
 * 为什么必须走内核：mouse_event / SendInput / InjectSyntheticPointerInput 产生的事件
 * 都带"注入"标记，而且根本不进 Raw Input 队列；游戏（UE4/Unity + Raw Input 或
 * DirectInput）读的正是 Raw Input 那条由 HID 设备驱动喂进来的队列。
 * 只有"由 HID 设备驱动上报的报文"才会被当成真实硬件输入。
 *
 * 架构（与 GameViewer 的 uuycinput.sys 同构）：
 *   用户态拼好 HID 报文 → WriteFile / DeviceIoControl
 *     → 驱动排队 + 合并相对位移
 *     → VHF 说"可以了"（EvtVhfReadyForNextReadReport）
 *     → VhfReadReportSubmit 上报
 *     → hidclass → Raw Input（WM_INPUT）+ 系统输入队列
 *
 * 三个 Collection（见 Public.h）：键盘 / 相对鼠标 / 绝对鼠标。
 */

#include <ntddk.h>
#include <wdf.h>
#include <vhf.h>
#include "Public.h"

#define VHID_TAG 'diHV'

/* 队列深度：250Hz 上报下够缓冲 256ms。满了就丢最旧的一条并计数，绝不阻塞调用方。 */
#define VHID_QUEUE_DEPTH 64
#define VHID_MAX_LEN     9

typedef struct _VHID_SLOT {
    UCHAR Len;                  /* 含 Report ID 的总字节数 */
    UCHAR Bytes[VHID_MAX_LEN];  /* Bytes[0] = Report ID */
} VHID_SLOT;

typedef struct _VHID_CONTEXT {
    VHFHANDLE   Vhf;
    WDFSPINLOCK Lock;           /* 保护队列 + Ready + 提交（ready 回调可能跑在 DISPATCH_LEVEL） */
    BOOLEAN     Ready;          /* VHF 是否允许再提交一条 */
    UCHAR       Head;
    UCHAR       Count;
    VHID_SLOT   Slots[VHID_QUEUE_DEPTH];
    LONG        Submitted;
    LONG        Dropped;
    LONG        Merged;
} VHID_CONTEXT, *PVHID_CONTEXT;

WDF_DECLARE_CONTEXT_TYPE_WITH_NAME(VHID_CONTEXT, VhidGetContext)

/* ------------------------------------------------------------------ */
/* HID 报告描述符                                                      */
/* ------------------------------------------------------------------ */
static const UCHAR g_ReportDescriptor[] = {
    /* ===== Collection 1：键盘（Report ID 1，9 字节） ===== */
    0x05, 0x01,        /* Usage Page (Generic Desktop)         */
    0x09, 0x06,        /* Usage (Keyboard)                     */
    0xA1, 0x01,        /* Collection (Application)             */
    0x85, 0x01,        /*   Report ID (1)                      */
    0x05, 0x07,        /*   Usage Page (Keyboard/Keypad)       */
    0x19, 0xE0,        /*   Usage Minimum (0xE0)               */
    0x29, 0xE7,        /*   Usage Maximum (0xE7)               */
    0x15, 0x00,        /*   Logical Minimum (0)                */
    0x25, 0x01,        /*   Logical Maximum (1)                */
    0x75, 0x01,        /*   Report Size (1)                    */
    0x95, 0x08,        /*   Report Count (8)                   */
    0x81, 0x02,        /*   Input (Data,Var,Abs) 修饰键位图     */
    0x95, 0x01,        /*   Report Count (1)                   */
    0x75, 0x08,        /*   Report Size (8)                    */
    0x81, 0x01,        /*   Input (Const) 保留字节              */
    0x95, 0x06,        /*   Report Count (6)                   */
    0x75, 0x08,        /*   Report Size (8)                    */
    0x15, 0x00,        /*   Logical Minimum (0)                */
    0x25, 0x65,        /*   Logical Maximum (101)              */
    0x05, 0x07,        /*   Usage Page (Keyboard/Keypad)       */
    0x19, 0x00,        /*   Usage Minimum (0)                  */
    0x29, 0x65,        /*   Usage Maximum (101)                */
    0x81, 0x00,        /*   Input (Data,Array,Abs) 6 键同时按  */
    0xC0,              /* End Collection                       */

    /* ===== Collection 2：相对鼠标（Report ID 2，8 字节） ===== */
    0x05, 0x01,        /* Usage Page (Generic Desktop)         */
    0x09, 0x02,        /* Usage (Mouse)                        */
    0xA1, 0x01,        /* Collection (Application)             */
    0x85, 0x02,        /*   Report ID (2)                      */
    0x09, 0x01,        /*   Usage (Pointer)                    */
    0xA1, 0x00,        /*   Collection (Physical)              */
    0x05, 0x09,        /*     Usage Page (Button)              */
    0x19, 0x01,        /*     Usage Minimum (1)                */
    0x29, 0x05,        /*     Usage Maximum (5)                */
    0x15, 0x00,        /*     Logical Minimum (0)              */
    0x25, 0x01,        /*     Logical Maximum (1)              */
    0x75, 0x01,        /*     Report Size (1)                  */
    0x95, 0x05,        /*     Report Count (5)                 */
    0x81, 0x02,        /*     Input (Data,Var,Abs) 左/右/中/侧1/侧2 */
    0x75, 0x03,        /*     Report Size (3)                  */
    0x95, 0x01,        /*     Report Count (1)                 */
    0x81, 0x01,        /*     Input (Const) 补齐 3 位           */
    0x05, 0x01,        /*     Usage Page (Generic Desktop)     */
    0x09, 0x30,        /*     Usage (X)                        */
    0x09, 0x31,        /*     Usage (Y)                        */
    0x16, 0x01, 0x80,  /*     Logical Minimum (-32767)         */
    0x26, 0xFF, 0x7F,  /*     Logical Maximum (32767)          */
    0x75, 0x10,        /*     Report Size (16)                 */
    0x95, 0x02,        /*     Report Count (2)                 */
    0x81, 0x06,        /*     Input (Data,Var,Rel) X/Y 增量     */
    0x09, 0x38,        /*     Usage (Wheel)                    */
    0x15, 0x81,        /*     Logical Minimum (-127)           */
    0x25, 0x7F,        /*     Logical Maximum (127)            */
    0x75, 0x08,        /*     Report Size (8)                  */
    0x95, 0x01,        /*     Report Count (1)                 */
    0x81, 0x06,        /*     Input (Data,Var,Rel) 滚轮         */
    0x05, 0x0C,        /*     Usage Page (Consumer)            */
    0x0A, 0x38, 0x02,  /*     Usage (AC Pan) 横向滚轮           */
    0x15, 0x81,        /*     Logical Minimum (-127)           */
    0x25, 0x7F,        /*     Logical Maximum (127)            */
    0x75, 0x08,        /*     Report Size (8)                  */
    0x95, 0x01,        /*     Report Count (1)                 */
    0x81, 0x06,        /*     Input (Data,Var,Rel)             */
    0xC0,              /*   End Collection (Physical)          */
    0xC0,              /* End Collection (Application)         */

    /* ===== Collection 3：绝对鼠标（Report ID 3，8 字节） ===== */
    0x05, 0x01,        /* Usage Page (Generic Desktop)         */
    0x09, 0x02,        /* Usage (Mouse)                        */
    0xA1, 0x01,        /* Collection (Application)             */
    0x85, 0x03,        /*   Report ID (3)                      */
    0x09, 0x01,        /*   Usage (Pointer)                    */
    0xA1, 0x00,        /*   Collection (Physical)              */
    0x05, 0x09,        /*     Usage Page (Button)              */
    0x19, 0x01,        /*     Usage Minimum (1)                */
    0x29, 0x05,        /*     Usage Maximum (5)                */
    0x15, 0x00,        /*     Logical Minimum (0)              */
    0x25, 0x01,        /*     Logical Maximum (1)              */
    0x75, 0x01,        /*     Report Size (1)                  */
    0x95, 0x05,        /*     Report Count (5)                 */
    0x81, 0x02,        /*     Input (Data,Var,Abs)             */
    0x75, 0x03,        /*     Report Size (3)                  */
    0x95, 0x01,        /*     Report Count (1)                 */
    0x81, 0x01,        /*     Input (Const)                    */
    0x05, 0x01,        /*     Usage Page (Generic Desktop)     */
    0x09, 0x30,        /*     Usage (X)                        */
    0x09, 0x31,        /*     Usage (Y)                        */
    0x15, 0x00,        /*     Logical Minimum (0)              */
    0x26, 0xFF, 0x7F,  /*     Logical Maximum (32767)          */
    0x75, 0x10,        /*     Report Size (16)                 */
    0x95, 0x02,        /*     Report Count (2)                 */
    0x81, 0x02,        /*     Input (Data,Var,Abs) 绝对坐标     */
    0x09, 0x38,        /*     Usage (Wheel)                    */
    0x15, 0x81,        /*     Logical Minimum (-127)           */
    0x25, 0x7F,        /*     Logical Maximum (127)            */
    0x75, 0x08,        /*     Report Size (8)                  */
    0x95, 0x01,        /*     Report Count (1)                 */
    0x81, 0x06,        /*     Input (Data,Var,Rel) 滚轮         */
    0x05, 0x0C,        /*     Usage Page (Consumer)            */
    0x0A, 0x38, 0x02,  /*     Usage (AC Pan)                   */
    0x15, 0x81,        /*     Logical Minimum (-127)           */
    0x25, 0x7F,        /*     Logical Maximum (127)            */
    0x75, 0x08,        /*     Report Size (8)                  */
    0x95, 0x01,        /*     Report Count (1)                 */
    0x81, 0x06,        /*     Input (Data,Var,Rel)             */
    0xC0,              /*   End Collection (Physical)          */
    0xC0               /* End Collection (Application)         */
};

/* ------------------------------------------------------------------ */
/* 报文队列（必须在 Lock 里调用）                                       */
/* ------------------------------------------------------------------ */

static UCHAR
VhidExpectedPayload(_In_ UCHAR ReportId)
{
    switch (ReportId) {
    case LANREMOTE_VHID_REPORT_ID_KEYBOARD:   return LANREMOTE_VHID_LEN_KEYBOARD - 1;
    case LANREMOTE_VHID_REPORT_ID_MOUSE:      return LANREMOTE_VHID_LEN_MOUSE - 1;
    case LANREMOTE_VHID_REPORT_ID_MOUSE_ABS:  return LANREMOTE_VHID_LEN_MOUSE_ABS - 1;
    default:                                  return 0;
    }
}

static LONG
VhidClamp16(_In_ LONG Value)
{
    if (Value > 32767)  return 32767;
    if (Value < -32767) return -32767;
    return Value;
}

static SHORT
VhidReadI16(_In_ const UCHAR *p)
{
    return (SHORT)((USHORT)(p[0] | ((USHORT)p[1] << 8)));
}

static VOID
VhidWriteI16(_Inout_updates_(2) UCHAR *p, _In_ SHORT Value)
{
    USHORT v = (USHORT)Value;
    p[0] = (UCHAR)(v & 0xFF);
    p[1] = (UCHAR)(v >> 8);
}

/* 把一条报文压进队列；相对鼠标且按键/滚轮都没变时直接累加位移，不占队列深度。
   —— 这是"高回报率鼠标 + VHF 一次只能挂一条"之间的关键缓冲：即使 HID 侧一时慢，
   位移也不会丢，只会晚一点到。 */
static VOID
VhidPushLocked(_In_ PVHID_CONTEXT Ctx, _In_reads_(Len) const UCHAR *Bytes, _In_ UCHAR Len)
{
    VHID_SLOT *slot;
    VHID_SLOT *tail;

    if (Ctx->Count > 0) {
        tail = &Ctx->Slots[(Ctx->Head + Ctx->Count - 1) % VHID_QUEUE_DEPTH];

        if (Bytes[0] == LANREMOTE_VHID_REPORT_ID_MOUSE &&
            tail->Bytes[0] == LANREMOTE_VHID_REPORT_ID_MOUSE &&
            Len == LANREMOTE_VHID_LEN_MOUSE && tail->Len == LANREMOTE_VHID_LEN_MOUSE &&
            tail->Bytes[1] == Bytes[1] &&      /* 按键状态一致 */
            Bytes[6] == 0 && Bytes[7] == 0 &&  /* 新报文不带滚轮 */
            tail->Bytes[6] == 0 && tail->Bytes[7] == 0) {

            LONG dx = (LONG)VhidReadI16(&tail->Bytes[2]) + (LONG)VhidReadI16(&Bytes[2]);
            LONG dy = (LONG)VhidReadI16(&tail->Bytes[4]) + (LONG)VhidReadI16(&Bytes[4]);

            VhidWriteI16(&tail->Bytes[2], (SHORT)VhidClamp16(dx));
            VhidWriteI16(&tail->Bytes[4], (SHORT)VhidClamp16(dy));
            InterlockedIncrement(&Ctx->Merged);
            return;
        }
    }

    if (Ctx->Count >= VHID_QUEUE_DEPTH) {
        InterlockedIncrement(&Ctx->Dropped);
        return;
    }

    slot = &Ctx->Slots[(Ctx->Head + Ctx->Count) % VHID_QUEUE_DEPTH];
    RtlCopyMemory(slot->Bytes, Bytes, Len);
    slot->Len = Len;
    Ctx->Count++;
}

/* VHF 允许提交时把队首送进去；成功一条就 Ready=FALSE，等下一次回调。 */
static VOID
VhidDrainLocked(_In_ PVHID_CONTEXT Ctx)
{
    HID_XFER_PACKET packet;
    NTSTATUS status;
    VHID_SLOT *slot;

    while (Ctx->Ready && Ctx->Count > 0) {
        slot = &Ctx->Slots[Ctx->Head];

        RtlZeroMemory(&packet, sizeof(packet));
        packet.reportBuffer = slot->Bytes;
        packet.reportBufferLen = slot->Len;
        packet.reportId = slot->Bytes[0];

        status = VhfReadReportSubmit(Ctx->Vhf, &packet);

        Ctx->Head = (UCHAR)((Ctx->Head + 1) % VHID_QUEUE_DEPTH);
        Ctx->Count--;

        if (NT_SUCCESS(status)) {
            Ctx->Ready = FALSE;
            InterlockedIncrement(&Ctx->Submitted);
        } else {
            InterlockedIncrement(&Ctx->Dropped);
            break;
        }
    }
}

/* ------------------------------------------------------------------ */
/* VHF 回调                                                            */
/* ------------------------------------------------------------------ */

static VOID
VhidEvtReadyForNextReport(_In_ PVOID Context)
{
    PVHID_CONTEXT ctx = (PVHID_CONTEXT)Context;

    if (ctx == NULL || ctx->Vhf == NULL) {
        return;
    }

    WdfSpinLockAcquire(ctx->Lock);
    ctx->Ready = TRUE;
    VhidDrainLocked(ctx);
    WdfSpinLockRelease(ctx->Lock);
}

/* ------------------------------------------------------------------ */
/* IO 入口                                                             */
/* ------------------------------------------------------------------ */

/* WriteFile 直写：缓冲区就是一条完整报文，第 0 字节 = Report ID。
   这是最少拷贝的路径（GameViewer 也是这条），250Hz 下每次约 20~40us。 */
static VOID
VhidEvtIoWrite(
    _In_ WDFQUEUE Queue,
    _In_ WDFREQUEST Request,
    _In_ size_t Length
)
{
    WDFDEVICE device = WdfIoQueueGetDevice(Queue);
    PVHID_CONTEXT ctx = VhidGetContext(device);
    NTSTATUS status;
    PVOID buffer = NULL;
    size_t bufferLength = 0;

    status = WdfRequestRetrieveInputBuffer(Request, 1, &buffer, &bufferLength);
    if (!NT_SUCCESS(status)) {
        WdfRequestComplete(Request, status);
        return;
    }

    if (Length > VHID_MAX_LEN) {
        WdfRequestComplete(Request, STATUS_INVALID_PARAMETER);
        return;
    }

    if (Length != (size_t)VhidExpectedPayload(((const UCHAR *)buffer)[0]) + 1) {
        WdfRequestComplete(Request, STATUS_INVALID_PARAMETER);
        return;
    }

    if (ctx->Vhf == NULL) {
        WdfRequestComplete(Request, STATUS_DEVICE_NOT_READY);
        return;
    }

    WdfSpinLockAcquire(ctx->Lock);
    VhidPushLocked(ctx, (const UCHAR *)buffer, (UCHAR)Length);
    VhidDrainLocked(ctx);
    WdfSpinLockRelease(ctx->Lock);

    WdfRequestCompleteWithInformation(Request, STATUS_SUCCESS, Length);
}

static VOID
VhidEvtIoDeviceControl(
    _In_ WDFQUEUE Queue,
    _In_ WDFREQUEST Request,
    _In_ size_t OutputBufferLength,
    _In_ size_t InputBufferLength,
    _In_ ULONG IoControlCode
)
{
    WDFDEVICE device = WdfIoQueueGetDevice(Queue);
    PVHID_CONTEXT ctx = VhidGetContext(device);
    NTSTATUS status = STATUS_INVALID_DEVICE_REQUEST;
    PVOID buffer = NULL;
    size_t length = 0;

    switch (IoControlCode) {

    case IOCTL_LANREMOTE_VHID_SUBMIT:
    {
        PLANREMOTE_VHID_REPORT report = NULL;

        if (ctx->Vhf == NULL) {
            status = STATUS_DEVICE_NOT_READY;
            break;
        }
        if (InputBufferLength < sizeof(LANREMOTE_VHID_REPORT)) {
            status = STATUS_BUFFER_TOO_SMALL;
            break;
        }

        status = WdfRequestRetrieveInputBuffer(Request, sizeof(LANREMOTE_VHID_REPORT),
                                              &buffer, &length);
        if (!NT_SUCCESS(status)) {
            break;
        }

        report = (PLANREMOTE_VHID_REPORT)buffer;
        if (report->Length == 0 ||
            report->Length != VhidExpectedPayload(report->ReportId)) {
            status = STATUS_INVALID_PARAMETER;
            break;
        }

        /* 拼成 WriteFile 那套"整条报文"格式再入队，只有一条代码路径 */
        {
            UCHAR raw[VHID_MAX_LEN];
            raw[0] = report->ReportId;
            RtlCopyMemory(&raw[1], report->Data, report->Length);

            WdfSpinLockAcquire(ctx->Lock);
            VhidPushLocked(ctx, raw, (UCHAR)(report->Length + 1));
            VhidDrainLocked(ctx);
            WdfSpinLockRelease(ctx->Lock);
        }

        status = STATUS_SUCCESS;
        break;
    }

    case IOCTL_LANREMOTE_VHID_STATS:
    {
        PLANREMOTE_VHID_STATS stats = NULL;

        UNREFERENCED_PARAMETER(OutputBufferLength);

        status = WdfRequestRetrieveOutputBuffer(Request, sizeof(LANREMOTE_VHID_STATS),
                                                &buffer, &length);
        if (!NT_SUCCESS(status)) {
            break;
        }

        stats = (PLANREMOTE_VHID_STATS)buffer;
        RtlZeroMemory(stats, sizeof(*stats));

        WdfSpinLockAcquire(ctx->Lock);
        stats->Queued = (ULONG)ctx->Count;
        stats->Ready  = ctx->Ready ? 1 : 0;
        WdfSpinLockRelease(ctx->Lock);

        stats->Submitted = (ULONG)InterlockedCompareExchange(&ctx->Submitted, 0, 0);
        stats->Dropped   = (ULONG)InterlockedCompareExchange(&ctx->Dropped, 0, 0);
        stats->Merged    = (ULONG)InterlockedCompareExchange(&ctx->Merged, 0, 0);

        status = STATUS_SUCCESS;
        WdfRequestCompleteWithInformation(Request, status, sizeof(*stats));
        return;
    }

    default:
        break;
    }

    WdfRequestComplete(Request, status);
}

/* ------------------------------------------------------------------ */
/* 设备与驱动                                                          */
/* ------------------------------------------------------------------ */

static VOID
VhidEvtFileCreate(
    _In_ WDFDEVICE Device,
    _In_ WDFREQUEST Request,
    _In_ WDFFILEOBJECT FileObject
)
{
    UNREFERENCED_PARAMETER(Device);
    UNREFERENCED_PARAMETER(FileObject);
    WdfRequestComplete(Request, STATUS_SUCCESS);
}

static VOID
VhidEvtCleanup(_In_ WDFOBJECT Object)
{
    PVHID_CONTEXT ctx = VhidGetContext((WDFDEVICE)Object);

    if (ctx->Vhf != NULL) {
        VhfDelete(ctx->Vhf, TRUE);
        ctx->Vhf = NULL;
    }
}

static NTSTATUS
VhidEvtDeviceAdd(
    _In_ WDFDRIVER Driver,
    _Inout_ PWDFDEVICE_INIT DeviceInit
)
{
    NTSTATUS status;
    WDFDEVICE device;
    WDF_OBJECT_ATTRIBUTES attributes;
    WDF_IO_QUEUE_CONFIG queueConfig;
    WDF_FILEOBJECT_CONFIG fileConfig;
    WDF_OBJECT_ATTRIBUTES lockAttributes;
    PVHID_CONTEXT ctx;
    VHF_CONFIG vhfConfig;
    UNICODE_STRING symlink = RTL_CONSTANT_STRING(LANREMOTE_VHID_SYMLINK);
    /* 只有 SYSTEM 和 Administrators 能打开：能写这个句柄 = 能在任意会话里敲键盘 */
    UNICODE_STRING sddl = RTL_CONSTANT_STRING(L"D:P(A;;GA;;;SY)(A;;GA;;;BA)");

    UNREFERENCED_PARAMETER(Driver);

    status = WdfDeviceInitAssignSDDLString(DeviceInit, &sddl);
    if (!NT_SUCCESS(status)) {
        return status;
    }

    WdfDeviceInitSetIoType(DeviceInit, WdfDeviceIoBuffered);
    WdfDeviceInitSetExclusive(DeviceInit, FALSE);

    WDF_FILEOBJECT_CONFIG_INIT(&fileConfig, VhidEvtFileCreate, WDF_NO_EVENT_CALLBACK, WDF_NO_EVENT_CALLBACK);
    WdfDeviceInitSetFileObjectConfig(DeviceInit, &fileConfig, WDF_NO_OBJECT_ATTRIBUTES);

    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(&attributes, VHID_CONTEXT);
    attributes.EvtCleanupCallback = VhidEvtCleanup;

    status = WdfDeviceCreate(&DeviceInit, &attributes, &device);
    if (!NT_SUCCESS(status)) {
        return status;
    }

    ctx = VhidGetContext(device);
    RtlZeroMemory(ctx, sizeof(*ctx));

    WDF_OBJECT_ATTRIBUTES_INIT(&lockAttributes);
    lockAttributes.ParentObject = device;
    status = WdfSpinLockCreate(&lockAttributes, &ctx->Lock);
    if (!NT_SUCCESS(status)) {
        return status;
    }

    status = WdfDeviceCreateSymbolicLink(device, &symlink);
    if (!NT_SUCCESS(status)) {
        DbgPrint("[LanRemoteVhid] CreateSymbolicLink failed 0x%08X\n", status);
        return status;
    }

    /* 顺序队列：按键/位移的先后顺序就是注入顺序，并发队列会把点击和移动打乱 */
    WDF_IO_QUEUE_CONFIG_INIT_DEFAULT_QUEUE(&queueConfig, WdfIoQueueDispatchSequential);
    queueConfig.EvtIoWrite = VhidEvtIoWrite;
    queueConfig.EvtIoDeviceControl = VhidEvtIoDeviceControl;
    status = WdfIoQueueCreate(device, &queueConfig, WDF_NO_OBJECT_ATTRIBUTES, WDF_NO_HANDLE);
    if (!NT_SUCCESS(status)) {
        return status;
    }

    VHF_CONFIG_INIT(&vhfConfig,
                    WdfDeviceWdmGetDeviceObject(device),
                    sizeof(g_ReportDescriptor),
                    (PVOID)g_ReportDescriptor);
    vhfConfig.VendorID = 0x1F3B;
    vhfConfig.ProductID = 0x0A01;
    vhfConfig.VersionNumber = 0x0100;
    vhfConfig.VhfClientContext = ctx;
    vhfConfig.EvtVhfReadyForNextReadReport = VhidEvtReadyForNextReport;

    status = VhfCreate(&vhfConfig, &ctx->Vhf);
    if (!NT_SUCCESS(status)) {
        DbgPrint("[LanRemoteVhid] VhfCreate failed 0x%08X\n", status);
        ctx->Vhf = NULL;
        return status;
    }

    status = VhfStart(ctx->Vhf);
    if (!NT_SUCCESS(status)) {
        DbgPrint("[LanRemoteVhid] VhfStart failed 0x%08X\n", status);
        VhfDelete(ctx->Vhf, TRUE);
        ctx->Vhf = NULL;
        return status;
    }

    DbgPrint("[LanRemoteVhid] composite HID ready (kbd/rel mouse/abs mouse)\n");
    return STATUS_SUCCESS;
}

NTSTATUS
DriverEntry(
    _In_ PDRIVER_OBJECT DriverObject,
    _In_ PUNICODE_STRING RegistryPath
)
{
    WDF_DRIVER_CONFIG config;
    NTSTATUS status;

    WDF_DRIVER_CONFIG_INIT(&config, VhidEvtDeviceAdd);

    status = WdfDriverCreate(DriverObject, RegistryPath, WDF_NO_OBJECT_ATTRIBUTES, &config, WDF_NO_HANDLE);
    if (!NT_SUCCESS(status)) {
        DbgPrint("[LanRemoteVhid] WdfDriverCreate failed 0x%08X\n", status);
    }
    return status;
}