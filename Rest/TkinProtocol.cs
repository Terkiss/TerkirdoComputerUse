using System.Buffers.Binary;

namespace TerkirdoComputer.Rest;

/// <summary>
/// Binary input frame opcode for the 32-byte TKIN v1 protocol.
/// </summary>
public enum TkinOp : byte
{
    MouseMoveRel = 0x01,
    MouseMoveAbs = 0x02,
    MouseButton = 0x03,
    MouseWheel = 0x04,
    KeySetState = 0x05,
    KeyTap = 0x06,
    CombinedTick = 0x07,
    ReleaseAll = 0x08,
    Ping = 0xFF
}

/// <summary>
/// Coordinate space encoded in bits 0..2 of <see cref="TkinPacket.Flags"/>.
/// </summary>
public enum TkinCoordSpace : byte
{
    Screen = 0,
    Window = 1,
    Client = 2,
    Image = 3,
    Normalized = 4,
    Vlm1000 = 5
}

/// <summary>
/// Bitflags encoded in <see cref="TkinPacket.Flags"/>.
/// </summary>
[Flags]
public enum TkinFlags : ushort
{
    None = 0x0000,
    CoordSpaceMask = 0x0007,
    IsAbsolute = 0x0008,
    ApplyButtons = 0x0010,
    ApplyKeys = 0x0020,
    KeysAreTap = 0x0040,
    FocusInterlock = 0x0080,
    RequestAck = 0x0100,
    WheelHoriz = 0x0200,
    UseScanCode = 0x0400,
    ReservedMask = 0xF800
}

/// <summary>
/// Mouse button bitmask encoded in <see cref="TkinPacket.ButtonMask"/>.
/// </summary>
[Flags]
public enum TkinButtons : byte
{
    None = 0x00,
    Left = 0x01,
    Right = 0x02,
    Middle = 0x04,
    X1 = 0x08,
    X2 = 0x10,
    ReservedMask = 0xE0
}

/// <summary>
/// Validation and dispatch error codes for TKIN v1 packets.
/// </summary>
public enum TkinErrorCode : byte
{
    None = 0,
    MalformedPacket = 1,
    VersionUnsupported = 2,
    InvalidOp = 3,
    InvalidVk = 4,
    PanicChordBlocked = 5,
    FocusInterlockBlocked = 6,
    CoordinateError = 7
}

/// <summary>
/// Immutable, zero-allocation representation of a 32-byte little-endian TKIN v1 packet
/// (<c>struct.pack("&lt;IBBHIiihBB6BH", ...)</c>).
/// </summary>
public readonly struct TkinPacket
{
    public uint Magic { get; }
    public byte Version { get; }
    public TkinOp Op { get; }
    public ushort Flags { get; }
    public uint TargetPid { get; }
    public int X { get; }
    public int Y { get; }
    public short WheelDelta { get; }
    public byte ButtonMask { get; }
    public byte VkCount { get; }
    public byte Vk0 { get; }
    public byte Vk1 { get; }
    public byte Vk2 { get; }
    public byte Vk3 { get; }
    public byte Vk4 { get; }
    public byte Vk5 { get; }
    public ushort Seq { get; }

    public TkinPacket(
        uint magic,
        byte version,
        TkinOp op,
        ushort flags,
        uint targetPid,
        int x,
        int y,
        short wheelDelta,
        byte buttonMask,
        byte vkCount,
        byte vk0,
        byte vk1,
        byte vk2,
        byte vk3,
        byte vk4,
        byte vk5,
        ushort seq)
    {
        Magic = magic;
        Version = version;
        Op = op;
        Flags = flags;
        TargetPid = targetPid;
        X = x;
        Y = y;
        WheelDelta = wheelDelta;
        ButtonMask = buttonMask;
        VkCount = vkCount;
        Vk0 = vk0;
        Vk1 = vk1;
        Vk2 = vk2;
        Vk3 = vk3;
        Vk4 = vk4;
        Vk5 = vk5;
        Seq = seq;
    }

    public static TkinPacket Create(
        TkinOp op,
        ushort flags = 0,
        uint targetPid = 0,
        int x = 0,
        int y = 0,
        short wheelDelta = 0,
        byte buttonMask = 0,
        ReadOnlySpan<byte> vks = default,
        ushort seq = 0)
    {
        if (vks.Length > TkinProtocol.MaxVkCount)
        {
            throw new ArgumentOutOfRangeException(
                nameof(vks),
                vks.Length,
                $"VK count cannot exceed {TkinProtocol.MaxVkCount}.");
        }

        byte vk0 = vks.Length > 0 ? vks[0] : (byte)0;
        byte vk1 = vks.Length > 1 ? vks[1] : (byte)0;
        byte vk2 = vks.Length > 2 ? vks[2] : (byte)0;
        byte vk3 = vks.Length > 3 ? vks[3] : (byte)0;
        byte vk4 = vks.Length > 4 ? vks[4] : (byte)0;
        byte vk5 = vks.Length > 5 ? vks[5] : (byte)0;

        return new TkinPacket(
            magic: TkinProtocol.Magic,
            version: TkinProtocol.CurrentVersion,
            op: op,
            flags: flags,
            targetPid: targetPid,
            x: x,
            y: y,
            wheelDelta: wheelDelta,
            buttonMask: buttonMask,
            vkCount: (byte)vks.Length,
            vk0: vk0,
            vk1: vk1,
            vk2: vk2,
            vk3: vk3,
            vk4: vk4,
            vk5: vk5,
            seq: seq);
    }

    public TkinCoordSpace CoordSpace => (TkinCoordSpace)(Flags & TkinProtocol.CoordSpaceMask);
    public string CoordSpaceName => TkinProtocol.GetCoordSpaceName((byte)(Flags & TkinProtocol.CoordSpaceMask));
    public bool IsAbsolute => (Flags & TkinProtocol.FlagIsAbsolute) != 0;
    public bool ApplyButtons => (Flags & TkinProtocol.FlagApplyButtons) != 0;
    public bool ApplyKeys => (Flags & TkinProtocol.FlagApplyKeys) != 0;
    public bool KeysAreTap => (Flags & TkinProtocol.FlagKeysAreTap) != 0;
    public bool FocusInterlock => (Flags & TkinProtocol.FlagFocusInterlock) != 0;
    public bool RequestAck => (Flags & TkinProtocol.FlagRequestAck) != 0;
    public bool WheelHoriz => (Flags & TkinProtocol.FlagWheelHoriz) != 0;
    public bool UseScanCode => (Flags & TkinProtocol.FlagUseScanCode) != 0;

    public byte GetVk(int index) => index switch
    {
        0 => Vk0,
        1 => Vk1,
        2 => Vk2,
        3 => Vk3,
        4 => Vk4,
        5 => Vk5,
        _ => throw new ArgumentOutOfRangeException(
            nameof(index),
            index,
            "VK index must be between 0 and 5.")
    };

    public int CopyVks(Span<int> destination)
    {
        int count = Math.Min((int)VkCount, TkinProtocol.MaxVkCount);
        if (destination.Length < count)
        {
            throw new ArgumentException(
                $"Destination span length ({destination.Length}) is smaller than VK count ({count}).",
                nameof(destination));
        }

        if (count > 0) destination[0] = Vk0;
        if (count > 1) destination[1] = Vk1;
        if (count > 2) destination[2] = Vk2;
        if (count > 3) destination[3] = Vk3;
        if (count > 4) destination[4] = Vk4;
        if (count > 5) destination[5] = Vk5;
        return count;
    }

    public int CopyVks(Span<byte> destination)
    {
        int count = Math.Min((int)VkCount, TkinProtocol.MaxVkCount);
        if (destination.Length < count)
        {
            throw new ArgumentException(
                $"Destination span length ({destination.Length}) is smaller than VK count ({count}).",
                nameof(destination));
        }

        if (count > 0) destination[0] = Vk0;
        if (count > 1) destination[1] = Vk1;
        if (count > 2) destination[2] = Vk2;
        if (count > 3) destination[3] = Vk3;
        if (count > 4) destination[4] = Vk4;
        if (count > 5) destination[5] = Vk5;
        return count;
    }
}

/// <summary>
/// Zero-allocation parser, serializer, validator, and metadata helpers for the 32-byte TKIN v1 binary input protocol.
/// </summary>
public static class TkinProtocol
{
    public const int PacketSize = 32;
    public const uint Magic = 0x4E494B54u; // 'TKIN' little-endian
    public const byte CurrentVersion = 1;
    public const int MaxVkCount = 6;
    public const byte MinValidVk = 0x01;
    public const byte MaxValidVk = 0xFE;

    public const ushort CoordSpaceMask = 0x0007;
    public const byte MaxCoordSpace = 5;
    public const ushort FlagIsAbsolute = 0x0008;
    public const ushort FlagApplyButtons = 0x0010;
    public const ushort FlagApplyKeys = 0x0020;
    public const ushort FlagKeysAreTap = 0x0040;
    public const ushort FlagFocusInterlock = 0x0080;
    public const ushort FlagRequestAck = 0x0100;
    public const ushort FlagWheelHoriz = 0x0200;
    public const ushort FlagUseScanCode = 0x0400;
    public const ushort FlagReservedMask = 0xF800;

    public const byte ButtonLmb = 0x01;
    public const byte ButtonRmb = 0x02;
    public const byte ButtonMmb = 0x04;
    public const byte ButtonX1 = 0x08;
    public const byte ButtonX2 = 0x10;
    public const byte ButtonReservedMask = 0xE0;

    public static bool IsValidOp(byte op) =>
        (op >= (byte)TkinOp.MouseMoveRel && op <= (byte)TkinOp.ReleaseAll) ||
        op == (byte)TkinOp.Ping;

    public static bool IsValidVk(byte vk) =>
        vk >= MinValidVk && vk <= MaxValidVk;

    public static bool TryParse(ReadOnlySpan<byte> buffer, out TkinPacket packet, out TkinErrorCode error)
    {
        if (buffer.Length != PacketSize)
        {
            packet = default;
            error = TkinErrorCode.MalformedPacket;
            return false;
        }

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
        if (magic != Magic)
        {
            packet = default;
            error = TkinErrorCode.MalformedPacket;
            return false;
        }

        byte version = buffer[0x04];
        if (version != CurrentVersion)
        {
            packet = default;
            error = TkinErrorCode.VersionUnsupported;
            return false;
        }

        byte opByte = buffer[0x05];
        if (!IsValidOp(opByte))
        {
            packet = default;
            error = TkinErrorCode.InvalidOp;
            return false;
        }

        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(0x06));
        if ((flags & FlagReservedMask) != 0)
        {
            packet = default;
            error = TkinErrorCode.MalformedPacket;
            return false;
        }

        if ((flags & CoordSpaceMask) > MaxCoordSpace)
        {
            packet = default;
            error = TkinErrorCode.MalformedPacket;
            return false;
        }

        byte buttonMask = buffer[0x16];
        if ((buttonMask & ButtonReservedMask) != 0)
        {
            packet = default;
            error = TkinErrorCode.MalformedPacket;
            return false;
        }

        byte vkCount = buffer[0x17];
        if (vkCount > MaxVkCount)
        {
            packet = default;
            error = TkinErrorCode.MalformedPacket;
            return false;
        }

        for (int i = 0; i < vkCount; i++)
        {
            if (!IsValidVk(buffer[0x18 + i]))
            {
                packet = default;
                error = TkinErrorCode.InvalidVk;
                return false;
            }
        }

        uint targetPid = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(0x08));
        int x = BinaryPrimitives.ReadInt32LittleEndian(buffer.Slice(0x0C));
        int y = BinaryPrimitives.ReadInt32LittleEndian(buffer.Slice(0x10));
        short wheelDelta = BinaryPrimitives.ReadInt16LittleEndian(buffer.Slice(0x14));
        ushort seq = BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(0x1E));

        packet = new TkinPacket(
            magic: magic,
            version: version,
            op: (TkinOp)opByte,
            flags: flags,
            targetPid: targetPid,
            x: x,
            y: y,
            wheelDelta: wheelDelta,
            buttonMask: buttonMask,
            vkCount: vkCount,
            vk0: buffer[0x18],
            vk1: buffer[0x19],
            vk2: buffer[0x1A],
            vk3: buffer[0x1B],
            vk4: buffer[0x1C],
            vk5: buffer[0x1D],
            seq: seq);

        error = TkinErrorCode.None;
        return true;
    }

    public static void Write(Span<byte> destination, in TkinPacket packet)
    {
        if (destination.Length < PacketSize)
        {
            throw new ArgumentOutOfRangeException(
                nameof(destination),
                destination.Length,
                $"Destination span must be at least {PacketSize} bytes.");
        }

        BinaryPrimitives.WriteUInt32LittleEndian(destination, packet.Magic);
        destination[0x04] = packet.Version;
        destination[0x05] = (byte)packet.Op;
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(0x06), packet.Flags);
        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(0x08), packet.TargetPid);
        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(0x0C), packet.X);
        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(0x10), packet.Y);
        BinaryPrimitives.WriteInt16LittleEndian(destination.Slice(0x14), packet.WheelDelta);
        destination[0x16] = packet.ButtonMask;
        destination[0x17] = packet.VkCount;
        destination[0x18] = packet.Vk0;
        destination[0x19] = packet.Vk1;
        destination[0x1A] = packet.Vk2;
        destination[0x1B] = packet.Vk3;
        destination[0x1C] = packet.Vk4;
        destination[0x1D] = packet.Vk5;
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(0x1E), packet.Seq);
    }

    public static string GetErrorCode(TkinErrorCode error) => error switch
    {
        TkinErrorCode.MalformedPacket => "tkin-malformed-packet",
        TkinErrorCode.VersionUnsupported => "tkin-version-unsupported",
        TkinErrorCode.InvalidOp => "tkin-invalid-op",
        TkinErrorCode.InvalidVk => "tkin-invalid-vk",
        TkinErrorCode.PanicChordBlocked => "tkin-panic-chord-blocked",
        TkinErrorCode.FocusInterlockBlocked => "tkin-focus-interlock-blocked",
        TkinErrorCode.CoordinateError => "tkin-coordinate-error",
        _ => string.Empty
    };

    public static string GetErrorReason(TkinErrorCode error) => error switch
    {
        TkinErrorCode.MalformedPacket => "Malformed TKIN packet (invalid size, magic, reserved bits, coord space, or VK count).",
        TkinErrorCode.VersionUnsupported => "Unsupported TKIN protocol version.",
        TkinErrorCode.InvalidOp => "Unsupported or unknown TKIN opcode.",
        TkinErrorCode.InvalidVk => "Virtual-key code outside valid range (0x01..0xFE).",
        TkinErrorCode.PanicChordBlocked => "Input blocked because panic chord (Ctrl+F12) is disallowed.",
        TkinErrorCode.FocusInterlockBlocked => "Input blocked by PID focus interlock.",
        TkinErrorCode.CoordinateError => "Failed to resolve target coordinates.",
        _ => string.Empty
    };

    public static bool TryGetCoordSpaceName(byte coordSpaceBits, out string name)
    {
        switch (coordSpaceBits)
        {
            case 0:
                name = "screen";
                return true;
            case 1:
                name = "window";
                return true;
            case 2:
                name = "client";
                return true;
            case 3:
                name = "image";
                return true;
            case 4:
                name = "normalized";
                return true;
            case 5:
                name = "vlm1000";
                return true;
            default:
                name = string.Empty;
                return false;
        }
    }

    public static string GetCoordSpaceName(byte coordSpaceBits) =>
        TryGetCoordSpaceName(coordSpaceBits, out string name) ? name : "unknown";

    public static string GetCoordSpaceName(TkinCoordSpace coordSpace) =>
        GetCoordSpaceName((byte)coordSpace);
}
