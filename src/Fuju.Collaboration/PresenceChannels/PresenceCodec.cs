using System.Text;

namespace Fuju.Collaboration;

/// <summary>
/// A <see cref="PresenceUpdate"/> as bytes: whom it is about, the part and the version, then the properties of that part.
/// Text that may be missing has a byte before it that says so, and a list has its length in two bytes.
/// </summary>
/// <remarks>
/// It refuses what is not an update. Whether the values make sense, and whether the sender may say so, is
/// <see cref="PresenceLink.Receive"/>'s to decide.
/// </remarks>
internal sealed class PresenceCodec : ICodec<PresenceUpdate>
{
    public string Format => "presence/1";

    public byte[] Encode(PresenceUpdate value)
    {
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes, Encoding.UTF8);
        writer.Write(value.Participant);
        writer.Write((byte)value.Part);
        writer.Write(value.Version);
        switch (value.Part)
        {
            case PresencePart.Participant:
                writer.Write(value.HasLeft);
                writer.Write(value.IsAgent);
                writer.Write(value.IsConnected);
                WriteText(writer, value.Name);
                WriteText(writer, value.Status);
                WriteList(writer, value.Following, WriteText);
                break;
            case PresencePart.Pointer:
                WritePlace(writer, value.Pointer);
                WritePlace(writer, value.Active);
                break;
            case PresencePart.Selection:
                WriteList(writer, value.Selection, WriteSelection);
                break;
            case PresencePart.View:
                writer.Write((byte)value.View.State);
                writer.Write(value.View.Grant);
                if (value.View.State != ViewState.Shown)
                    break; // Any other state has no page. One that was left in it is not for the other end.
                WriteText(writer, value.View.Page);
                WriteList(writer, value.View.Areas, WriteArea);
                break;
            default:
                throw new ArgumentException("The update has a part that does not exist.", nameof(value));
        }

        writer.Flush();
        return bytes.ToArray();
    }

    public PresenceUpdate Decode(ReadOnlySpan<byte> data)
    {
        using var bytes = new MemoryStream(data.ToArray(), writable: false);
        using var reader = new BinaryReader(bytes, Encoding.UTF8);
        try
        {
            PresenceUpdate update = Read(reader);
            return bytes.Position == bytes.Length ? update : throw new FormatException("The message goes on after the update.");
        }
        catch (IOException e)
        {
            throw new FormatException("The message ends inside the update.", e);
        }
    }

    private static PresenceUpdate Read(BinaryReader reader)
    {
        var update = new PresenceUpdate
        {
            Participant = reader.ReadString(),
            Part = (PresencePart)reader.ReadByte(),
            Version = reader.ReadInt64(),
        };
        switch (update.Part)
        {
            case PresencePart.Participant:
                return update with
                {
                    HasLeft = reader.ReadBoolean(),
                    IsAgent = reader.ReadBoolean(),
                    IsConnected = reader.ReadBoolean(),
                    Name = ReadText(reader),
                    Status = ReadText(reader),
                    Following = ReadList(reader, static reader => ReadText(reader)!),
                };
            case PresencePart.Pointer:
                return update with { Pointer = ReadPlace(reader), Active = ReadPlace(reader) };
            case PresencePart.Selection:
                return update with { Selection = ReadList(reader, ReadSelection) };
            case PresencePart.View:
                var view = new SharedView { State = (ViewState)reader.ReadByte(), Grant = reader.ReadInt64() };
                if (view.State > ViewState.Following)
                    throw new FormatException("The update has a view in a state that does not exist.");
                if (view.State == ViewState.Shown)
                    view = view with { Page = ReadText(reader), Areas = ReadList(reader, ReadArea) };
                return update with { View = view };
            default:
                throw new FormatException("The update has a part that does not exist.");
        }
    }

    private static void WriteText(BinaryWriter writer, string? text)
    {
        writer.Write(text is not null);
        if (text is not null)
            writer.Write(text);
    }

    private static string? ReadText(BinaryReader reader) => reader.ReadBoolean() ? reader.ReadString() : null;

    private static void WritePlace(BinaryWriter writer, Place? place)
    {
        writer.Write(place is not null);
        if (place is not { } known)
            return;
        WriteText(writer, known.Page);
        WriteText(writer, known.Area);
        WriteText(writer, known.Item);
        writer.Write(known.X);
        writer.Write(known.Y);
    }

    private static Place? ReadPlace(BinaryReader reader) => reader.ReadBoolean()
        ? new Place
        {
            Page = ReadText(reader),
            Area = ReadText(reader),
            Item = ReadText(reader),
            X = reader.ReadDouble(),
            Y = reader.ReadDouble(),
        }
        : null;

    private static void WriteSelection(BinaryWriter writer, SharedSelection selection)
    {
        WriteText(writer, selection.Page);
        WriteText(writer, selection.Area);
        WriteText(writer, selection.Item);
        writer.Write(selection.Anchor);
        writer.Write(selection.Caret);
    }

    private static SharedSelection ReadSelection(BinaryReader reader) => new()
    {
        Page = ReadText(reader),
        Area = ReadText(reader)!,
        Item = ReadText(reader)!,
        Anchor = reader.ReadInt32(),
        Caret = reader.ReadInt32(),
    };

    private static void WriteArea(BinaryWriter writer, AreaView area)
    {
        WriteText(writer, area.Area);
        WriteText(writer, area.Item);
        writer.Write(area.X);
        writer.Write(area.Y);
        writer.Write(area.Width);
        writer.Write(area.Height);
    }

    private static AreaView ReadArea(BinaryReader reader) => new()
    {
        Area = ReadText(reader)!,
        Item = ReadText(reader),
        X = reader.ReadDouble(),
        Y = reader.ReadDouble(),
        Width = reader.ReadDouble(),
        Height = reader.ReadDouble(),
    };

    // No more than the other end takes.
    private static void WriteList<T>(BinaryWriter writer, IReadOnlyList<T>? items, Action<BinaryWriter, T> write)
    {
        int count = Math.Min(items?.Count ?? 0, Participants.MaxShared);
        writer.Write((ushort)count);
        for (int i = 0; i < count; i++)
            write(writer, items![i]);
    }

    private static T[] ReadList<T>(BinaryReader reader, Func<BinaryReader, T> read)
    {
        int count = reader.ReadUInt16();
        if (count > Participants.MaxShared)
            throw new FormatException("The update has a list longer than any that is passed on.");
        var items = new T[count];
        for (int i = 0; i < count; i++)
            items[i] = read(reader);
        return items;
    }
}
