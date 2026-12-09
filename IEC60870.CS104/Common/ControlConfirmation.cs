//------------------------------------------------------------------------------
//  版权（除特别声明外）归 LFDCC 所有
//  源代码使用协议遵循本仓库的开源协议（MIT License）
//------------------------------------------------------------------------------

namespace IEC60870.CS104;

/// <summary>一次控制命令确认的快照。</summary>
/// <remarks>
/// 除 <see cref="RequestAsdu"/> 外全部只读。该字段由库在发送并拿到确认之后回填
/// （<c>internal set</c>），调用方只能读——无需在匹配器登记时预先编码请求。
/// </remarks>
public struct ControlConfirmation
{
    /// <summary>构造确认快照。</summary>
    public ControlConfirmation(TypeID typeId, int commonAddress, int ioa,
        bool isSelect, bool isNegative, bool isTest)
    {
        TypeId = typeId;
        CommonAddress = commonAddress;
        Ioa = ioa;
        IsSelect = isSelect;     // true = 预发确认；false = 执行确认
        IsNegative = isNegative; // true = 否定确认（被拒）
        IsTest = isTest;
        RequestAsdu = null;
        ResponseApdu = null;
    }

    /// <summary>构造带原始报文的确认快照。</summary>
    public ControlConfirmation(TypeID typeId, int commonAddress, int ioa,
        bool isSelect, bool isNegative, bool isTest,
        byte[] requestAsdu, byte[] responseApdu)
        : this(typeId, commonAddress, ioa, isSelect, isNegative, isTest)
    {
        RequestAsdu = requestAsdu;
        ResponseApdu = responseApdu;
    }

    /// <summary>确认对应的 ASDU 类型标识。</summary>
    public TypeID TypeId { get; }

    /// <summary>公共地址（CA）。</summary>
    public int CommonAddress { get; }

    /// <summary>信息对象地址（IOA）。</summary>
    public int Ioa { get; }

    /// <summary>true = 预发（select）确认；false = 执行确认。</summary>
    public bool IsSelect { get; }

    /// <summary>true = 否定确认（命令被拒绝）。</summary>
    public bool IsNegative { get; }

    /// <summary>true = 测试帧确认。</summary>
    public bool IsTest { get; }

    /// <summary>
    /// 本次命令<b>发出的 ASDU</b>（不含 APCI 帧头）。
    /// </summary>
    /// <remarks>
    /// 由 <c>SendControlCommandAndWaitAsync</c> 在拿到确认后回填，因此
    /// 直接 <c>await</c> 到的结果里一定非 null。
    /// 请求在发送时还没有分配 N(S)，故给 ASDU 本体而非完整 APDU。
    /// </remarks>
    public byte[] RequestAsdu { get; internal set; }

    /// <summary>
    /// 本次命令<b>收到的完整 APDU</b>（含 <c>0x68</c> + 长度 + 控制域 + ASDU）。
    /// </summary>
    /// <remarks>
    /// 由确认匹配器在认领这一帧时附带，因此<b>一定属于本次命令</b>——
    /// 不需要再从 <c>RawFrameReceived</c> 的全量事件流里按时间或类型猜归属。
    /// 可直接用于抓包对照、逐字节比对、落库存证。
    /// </remarks>
    public byte[] ResponseApdu { get; internal set; }

    /// <summary>阶段中文名：预发结束 / 执行完成。</summary>
    public string Phase => IsSelect ? "预发结束" : "执行完成";

    /// <inheritdoc/>
    public override string ToString() =>
        $"[{Phase}] Type={TypeId} IOA={Ioa} CA={CommonAddress} " +
        $"{(IsNegative ? "NEGATIVE(拒绝)" : "OK")}{(IsTest ? " [TEST]" : "")}";
}

/// <summary>
/// 控制命令确认的关联键与字段解析工具（零分配，直接读 <see cref="AsduView"/> 原始字节）。
/// 关联键 = (TypeID, 公共地址 CA, 信息对象地址 IOA, Select 位)。预发与执行共用同一 IOA,
/// 靠 Select 位区分，二者确认互不串台。
/// </summary>
internal static class ControlConfirmMatcher
{
    /// <summary>
    /// 由收到的 ASDU 重建完整 APDU，供确认/读应答结果对象携带。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 输出 <c>0x68 | 长度 | 控制域4 | ASDU</c>。长度与 ASDU 内容与线上帧完全一致，
    /// 可直接用于抓包对照、逐字节比对 ASDU 部分。
    /// </para>
    /// <para>
    /// <b>控制域的 N(S)/N(R) 填 0</b>：<see cref="AsduView"/> 不带序列号，而序列号对
    /// 「这次操作收到了什么内容」没有意义（它是链路层的滑动窗口状态）。
    /// 需要真实序号的场景用 <c>RawFrameReceived</c> 事件。
    /// </para>
    /// <para>
    /// <b>只在认领成功时调用</b>——周期上送、无关帧不会产生这次分配，
    /// 热路径开销与「有没有人在等确认」成正比，而不是与帧率成正比。
    /// </para>
    /// </remarks>
    internal static byte[] RebuildApdu(ReadOnlySpan<byte> asdu)
    {
        var apdu = new byte[ApduCodec.ApciLength + asdu.Length];
        ApduCodec.WriteIFormatHeader(apdu.AsSpan(0, ApduCodec.ApciLength), 0, 0, asdu.Length);
        asdu.CopyTo(apdu.AsSpan(ApduCodec.ApciLength));
        return apdu;
    }

    /// <summary>把 ASDU 编码成字节（结果对象携带请求报文用）。</summary>
    internal static byte[] EncodeAsdu(ASDU asdu, ApplicationLayerParameters al)
    {
        if (asdu == null || al == null)
        {
            return null;
        }

        var writer = new AsduWriter(new byte[ApduCodec.MaxApduLength]);
        asdu.Encode(ref writer, al);

        var result = new byte[writer.Position];
        writer.Written.CopyTo(result);
        return result;
    }
    /// <summary>构造 (TypeID, CA, IOA, Select) 四元组关联键。</summary>
    internal static long MakeKey(TypeID type, int ca, int ioa, bool select) =>
        ((long)type << 48) | ((long)(ca & 0xffff) << 32) | ((long)(ioa & 0xffffff) << 8) | (select ? 1L : 0L);

    /// <summary>从收到的 ACT-CON 原始字节读 IOA（小端，宽度由应用层参数决定）。</summary>
    internal static int ReadIoa(in AsduView view, ApplicationLayerParameters al)
    {
        var raw = view.Raw;
        var off = view.HeaderLength;
        var ioa = 0;
        for (var i = 0; i < al.SizeOfIOA && off + i < raw.Length; i++)
        {
            ioa |= raw[off + i] << (8 * i);
        }

        return ioa;
    }

    /// <summary>
    /// 控制命令「限定词字节」（含 Select 位）相对信息元素起点的偏移（不含 IOA）。
    /// 返回 -1 表示该类型无 Select 位（如 C_BO_NA_1 / C_BO_TA_1）。
    /// </summary>
    /// <remarks>
    /// 各命令类型的信息元素布局不同：
    /// <list type="bullet">
    /// <item>C_SC/DC/RC（SCO/DCQ/RCO 即限定词本身）：偏移 0；</item>
    /// <item>C_SE_NA_1/NB_1（2 字节归一化/标度化值 + QOS）：偏移 2；</item>
    /// <item>C_SE_NC_1（4 字节短浮点值 + QOS）：偏移 4；</item>
    /// <item>带 CP56Time2a 的变体：时标追加在限定词之后，<b>不改变限定词偏移</b>；</item>
    /// <item>C_BO_NA_1 / C_BO_TA_1：仅 32 位串，无 Select 位。</item>
    /// </list>
    /// 这是接收侧读取 Select 位的唯一事实源，必须与发送侧
    /// <see cref="GetSelectBit(InformationObject)"/>（类型化读取）保持一致。
    /// </remarks>
    private static int SelectQualifierOffset(TypeID type) => type switch
    {
        TypeID.C_SC_NA_1 or TypeID.C_DC_NA_1 or TypeID.C_RC_NA_1 => 0,
        TypeID.C_SC_TA_1 or TypeID.C_DC_TA_1 or TypeID.C_RC_TA_1 => 0,
        TypeID.C_SE_NA_1 or TypeID.C_SE_NB_1 or TypeID.C_SE_TA_1 or TypeID.C_SE_TB_1 => 2,
        TypeID.C_SE_NC_1 or TypeID.C_SE_TC_1 => 4,
        TypeID.C_BO_NA_1 or TypeID.C_BO_TA_1 => -1,
        _ => -1 // 非控制命令无 Select 位
    };

    /// <summary>从收到的 ACT-CON 读 Select 位（限定词字节 bit7），零分配。</summary>
    /// <remarks>
    /// 限定词在信息元素内的偏移随类型而异（见 <see cref="SelectQualifierOffset"/>）——
    /// 早期实现固定用 <c>HeaderLength + SizeOfIOA</c>，对 C_SE_* 会误读值的低字节 bit7，
    /// 导致设定值低位恰好置位时确认匹配失败而超时（已修复）。
    /// </remarks>
    internal static bool ReadSelectBit(in AsduView view, ApplicationLayerParameters al)
    {
        var rel = SelectQualifierOffset(view.TypeId);
        if (rel < 0)
        {
            return false; // 无 Select 位
        }

        var raw = view.Raw;
        var off = view.HeaderLength + al.SizeOfIOA + rel;
        if (off < raw.Length)
        {
            return (raw[off] & 0x80) != 0;
        }

        return false;
    }

    /// <summary>
    /// 读取控制命令的 Select 位（预发=true / 执行=false）。各命令类型 Select 位位置不同：
    /// C_SC/DC/RC 在 IOA 后第 1 字节（SCO/DCQ/RCO）；C_SE_NA/NB 在 2 字节值之后的 QOS、
    /// C_SE_NC 在 4 字节值之后的 QOS。类型化读取各自属性最稳妥，避免字节偏移假设。
    /// 无 Select 位的命令（如 C_BO_NA_1 / C_BO_TA_1）按执行（false）处理。
    /// </summary>
    /// <remarks>
    /// <see cref="StepCommand"/>（C_RC_NA_1 / C_RC_TA_1）虽继承自 <see cref="DoubleCommand"/>、
    /// 类型模式已能命中，此处仍显式列出：避免将来 <see cref="StepCommand"/> 不再继承
    /// <see cref="DoubleCommand"/> 时静默落入 <c>_ => false</c>，导致预发（select）确认的
    /// 关联键永远等于执行（false），预发确认匹配不上而超时。
    /// </remarks>
    internal static bool GetSelectBit(InformationObject io) => io switch
    {
        SingleCommand sc => sc.Select,
        StepCommand rc => rc.Select,
        DoubleCommand dc => dc.Select,
        SetpointCommandNormalized s => s.QOS.Select,
        SetpointCommandScaled s => s.QOS.Select,
        SetpointCommandShort s => s.QOS.Select,
        _ => false
    };
}
