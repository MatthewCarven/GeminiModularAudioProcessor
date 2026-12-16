namespace ModularAudioRouter.Core.Engine;

public enum PortKind
{
    Audio,
    Cv,
}

public enum PortDirection
{
    Input,
    Output,
}

public sealed record PortDescriptor(
    int Index,
    string Name,
    PortKind Kind,
    PortDirection Direction,
    string? Tooltip = null);

public static class PinIdCodec
{
    public static int Encode(int nodeId, PortDirection direction, int portIndex)
    {
        if (nodeId <= 0 || portIndex < 0 || portIndex > 127)
        {
            throw new ArgumentOutOfRangeException(nameof(portIndex), "NodeId must be > 0 and PortIndex in [0, 127].");
        }

        int dirBit = direction == PortDirection.Output ? 1 : 0;
        return (nodeId << 8) | (dirBit << 7) | (portIndex & 0x7F);
    }

    public static (int NodeId, PortDirection Direction, int PortIndex) Decode(int pinId)
    {
        int nodeId = pinId >> 8;
        PortDirection dir = ((pinId >> 7) & 1) == 1 ? PortDirection.Output : PortDirection.Input;
        int portIndex = pinId & 0x7F;
        return (nodeId, dir, portIndex);
    }

    public static bool TryNormalizeConnection(
        int startPinId,
        int endPinId,
        out int sourceNodeId,
        out int sourcePortIndex,
        out int targetNodeId,
        out int targetPortIndex)
    {
        var (aNode, aDir, aPort) = Decode(startPinId);
        var (bNode, bDir, bPort) = Decode(endPinId);

        if (aDir == PortDirection.Output && bDir == PortDirection.Input)
        {
            sourceNodeId = aNode;
            sourcePortIndex = aPort;
            targetNodeId = bNode;
            targetPortIndex = bPort;
            return true;
        }

        if (aDir == PortDirection.Input && bDir == PortDirection.Output)
        {
            sourceNodeId = bNode;
            sourcePortIndex = bPort;
            targetNodeId = aNode;
            targetPortIndex = aPort;
            return true;
        }

        sourceNodeId = 0;
        sourcePortIndex = 0;
        targetNodeId = 0;
        targetPortIndex = 0;
        return false;
    }
}
