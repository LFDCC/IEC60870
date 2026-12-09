//------------------------------------------------------------------------------
//  版权（除特别声明外）归 LFDCC 所有
//  源代码使用协议遵循本仓库的开源协议（MIT License）
//------------------------------------------------------------------------------

namespace IEC60870.CS104;

/// <summary>
/// 一次读命令（C_RD_NA_1）应答的快照（不可变）。
/// </summary>
/// <remarks>
/// 读命令的应答与命令确认不同：<b>类型标识由点本身决定</b>（M_SP_NA_1 / M_ME_NC_1 …），
/// 请求方事先不知道，因此 <see cref="TypeId"/> 是「实际回来的数据类型」而非 102。
/// 应答正常时为被读点的值（<see cref="Value"/>），装置拒绝读时为 C_RD_NA_1 的否定应答
/// （<see cref="IsNegative"/> 为 true、<see cref="Value"/> 为 null）。
/// </remarks>
public struct ReadResponse
{
    /// <summary>构造读命令应答快照。</summary>
    public ReadResponse(TypeID typeId, int commonAddress, int ioa,
        bool isNegative, InformationObject value, bool isTest)
    {
        TypeId = typeId;
        CommonAddress = commonAddress;
        Ioa = ioa;
        IsNegative = isNegative;
        Value = value;
        IsTest = isTest;
        RequestAsdu = null;
        ResponseApdu = null;
    }

    /// <summary>构造带原始报文的读命令应答快照。</summary>
    public ReadResponse(TypeID typeId, int commonAddress, int ioa,
        bool isNegative, InformationObject value, bool isTest,
        byte[] requestAsdu, byte[] responseApdu)
        : this(typeId, commonAddress, ioa, isNegative, value, isTest)
    {
        RequestAsdu = requestAsdu;
        ResponseApdu = responseApdu;
    }

    /// <summary>实际应答的 ASDU 类型标识（被读点的数据类型，不是 C_RD_NA_1）。</summary>
    public TypeID TypeId { get; }

    /// <summary>公共地址（CA）。</summary>
    public int CommonAddress { get; }

    /// <summary>信息对象地址（IOA）。</summary>
    public int Ioa { get; }

    /// <summary>true = 装置否定应答（不支持读 / 无此点 / 未知地址）。</summary>
    public bool IsNegative { get; }

    /// <summary>
    /// 解码后的点值（<see cref="MeasuredValueShort"/>、<see cref="SinglePointInformation"/> …）。
    /// 否定应答时为 null；应答到达但本端未注册该类型处理器时也为 null（此时
    /// <see cref="TypeId"/> 仍然有效，可用于自证收到了什么）。
    /// </summary>
    public InformationObject Value { get; }

    /// <summary>true = 测试帧应答（COT bit7）。</summary>
    public bool IsTest { get; }

    /// <summary>
    /// 本次读命令<b>发出的 ASDU</b>（C_RD_NA_1，不含 APCI 帧头）。
    /// </summary>
    /// <remarks>
    /// 由 <c>SendReadCommandAndWaitAsync</c> 在拿到应答后回填。
    /// 请求在发送时还没有分配 N(S)，故给 ASDU 本体而非完整 APDU。
    /// </remarks>
    public byte[] RequestAsdu { get; internal set; }

    /// <summary>
    /// 本次读命令<b>收到的完整 APDU</b>（含 <c>0x68</c> + 长度 + 控制域 + ASDU）。
    /// </summary>
    /// <remarks>
    /// 由读应答匹配器在认领这一帧时附带，因此<b>一定属于本次读</b>——
    /// 同一 IOA 的周期上送不会被误当成本次读的答案，也就不需要再从事件流里猜归属。
    /// 多元素 / 序列寻址时，每个等待者拿到的是<b>同一帧</b>的完整 APDU。
    /// </remarks>
    public byte[] ResponseApdu { get; internal set; }

    /// <inheritdoc/>
    public override string ToString() =>
        IsNegative
            ? $"[读拒绝] IOA={Ioa} CA={CommonAddress}{(IsTest ? " [TEST]" : "")}"
            : $"[读应答] Type={TypeId} IOA={Ioa} CA={CommonAddress} " +
              $"{(Value == null ? "(未解码)" : Value.GetType().Name)}{(IsTest ? " [TEST]" : "")}";
}
