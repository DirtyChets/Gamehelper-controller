// <copyright file="PadBinding.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace AutoHotKeyTrigger
{
    /// <summary>
    ///     A gamepad control that a rule presses (through PadForge) instead of a keyboard key
    ///     while GameHelper is in controller mode. Saved inside the rule in settings.txt.
    /// </summary>
    public sealed class PadBinding
    {
        /// <summary>PadForge's id of the device the control belongs to.</summary>
        public string DeviceId = string.Empty;

        /// <summary>PadForge's name of that device. Used to find it again if the id changes.</summary>
        public string DeviceName = string.Empty;

        /// <summary>The control's name as PadForge's pipe takes it, e.g. "A" or "DPadRight".</summary>
        public string Control = string.Empty;

        /// <summary>The value sent: "1" for buttons and hat directions, "100%" / "-100%" for axes.</summary>
        public string Value = "1";

        /// <summary>Text shown in the UI.</summary>
        public string Display = string.Empty;

        /// <summary>
        ///     Initializes a new instance of the <see cref="PadBinding" /> class (needed by the json loader).
        /// </summary>
        public PadBinding()
        {
        }

        /// <summary>
        ///     Initializes a new instance of the <see cref="PadBinding" /> class by copying another one.
        /// </summary>
        /// <param name="other">binding to copy.</param>
        public PadBinding(PadBinding other)
        {
            this.DeviceId = other.DeviceId;
            this.DeviceName = other.DeviceName;
            this.Control = other.Control;
            this.Value = other.Value;
            this.Display = other.Display;
        }

        /// <inheritdoc />
        public override string ToString()
        {
            return string.IsNullOrEmpty(this.DeviceName) ? this.Display : $"{this.Display} ({this.DeviceName})";
        }
    }
}
