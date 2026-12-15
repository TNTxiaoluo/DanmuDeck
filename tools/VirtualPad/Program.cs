using System.Runtime.InteropServices;
using Nefarius.ViGEm.Client;
using Nefarius.ViGEm.Client.Targets;
using Nefarius.ViGEm.Client.Targets.Xbox360;

// Drives a virtual Xbox 360 controller (ViGEmBus) and the keyboard so the
// test build's gamepad / keyboard hint switching can be scripted on a PC.
// Steps run in order, e.g.:
//   VirtualPad connect wait:4 press:A wait:2 key:RightArrow wait:2 press:Right disconnect
//   press:<A|B|X|Y|Start|Back|Up|Down|Left|Right|LeftShoulder|RightShoulder>
//   key:<ConsoleKey name: RightArrow|LeftArrow|UpArrow|DownArrow|Enter|Escape|F12>   (SendInput to the foreground window)
//   shot:<file.png>  capture the primary screen
//   stick:<x>,<y>  left stick for 300 ms (-32768..32767)
using var client = new ViGEmClient();
IXbox360Controller pad = null;
foreach (var step in args)
{
    var (verb, value) = step.Contains(':') ? (step[..step.IndexOf(':')], step[(step.IndexOf(':') + 1)..]) : (step, "");
    Console.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff") + " " + step);
    switch (verb)
    {
        case "connect": pad = client.CreateXbox360Controller(); pad.Connect(); break;
        case "disconnect": pad?.Disconnect(); pad = null; break;
        case "wait": Thread.Sleep((int)(double.Parse(value, System.Globalization.CultureInfo.InvariantCulture) * 1000)); break;
        case "press":
            var button = value switch
            {
                "A" => Xbox360Button.A, "B" => Xbox360Button.B, "X" => Xbox360Button.X, "Y" => Xbox360Button.Y,
                "Start" => Xbox360Button.Start, "Back" => Xbox360Button.Back,
                "Up" => Xbox360Button.Up, "Down" => Xbox360Button.Down, "Left" => Xbox360Button.Left, "Right" => Xbox360Button.Right,
                "LeftShoulder" => Xbox360Button.LeftShoulder, "RightShoulder" => Xbox360Button.RightShoulder,
                _ => throw new ArgumentException("unknown button " + value)
            };
            pad.SetButtonState(button, true); Thread.Sleep(120); pad.SetButtonState(button, false); Thread.Sleep(120);
            break;
        case "stick":
            var xy = value.Split(',').Select(short.Parse).ToArray();
            pad.SetAxisValue(Xbox360Axis.LeftThumbX, xy[0]); pad.SetAxisValue(Xbox360Axis.LeftThumbY, xy[1]);
            Thread.Sleep(300); pad.SetAxisValue(Xbox360Axis.LeftThumbX, 0); pad.SetAxisValue(Xbox360Axis.LeftThumbY, 0);
            break;
        case "key": Key.Tap((ushort)Enum.Parse<ConsoleKey>(value)); break;
        case "shot":
            var bounds = System.Windows.Forms.Screen.PrimaryScreen.Bounds;
            using (var bitmap = new System.Drawing.Bitmap(bounds.Width, bounds.Height))
            {
                using (var g = System.Drawing.Graphics.FromImage(bitmap)) g.CopyFromScreen(bounds.Location, System.Drawing.Point.Empty, bounds.Size);
                bitmap.Save(value, System.Drawing.Imaging.ImageFormat.Png);
            }
            break;
        default: throw new ArgumentException("unknown step " + step);
    }
}
pad?.Disconnect();

static class Key
{
    [StructLayout(LayoutKind.Sequential)] struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr extra; }
    [StructLayout(LayoutKind.Explicit, Size = 40)] struct INPUT { [FieldOffset(0)] public uint type; [FieldOffset(8)] public KEYBDINPUT ki; }
    [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint n, INPUT[] inputs, int size);
    internal static void Tap(ushort vk)
    {
        var down = new INPUT { type = 1, ki = new KEYBDINPUT { wVk = vk } };
        var up = new INPUT { type = 1, ki = new KEYBDINPUT { wVk = vk, dwFlags = 2 } };
        SendInput(2, new[] { down, up }, Marshal.SizeOf<INPUT>());
        Thread.Sleep(150);
    }
}
