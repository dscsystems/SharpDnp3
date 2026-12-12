// Copyright (C) 2026 Ricardo Olsen / DSC Systems.
//
// This program is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by the Free
// Software Foundation, either version 3 of the License, or (at your option)
// any later version. It is distributed WITHOUT ANY WARRANTY; without even the
// implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU General Public License for more details, in the LICENSE file at
// the root of this repository or at <https://www.gnu.org/licenses/>.

using System.Globalization;
using System.Text;

namespace SharpDnp3.Tools.Outstation;

public sealed partial class MemoryFileHandler
{
    /// <summary>
    /// Builds the device's filesystem from the simulated plant, so the
    /// configuration a master reads back describes the device it is talking to.
    /// </summary>
    public MemoryFileHandler(PlantConfig plant, DeviceConfig device, bool readOnly)
        : this(DeviceFile(plant, device), PointsFile(plant), ConfigFile(plant), readOnly)
    {
    }

    // ---------- the synthesised content ----------

    /// <summary>
    /// The identification a real RTU exposes: what it is, what it runs, and the
    /// addresses it answers on.
    /// </summary>
    private static string DeviceFile(PlantConfig plant, DeviceConfig device)
    {
        var b = new StringBuilder();

        // The same identity the device answers a group 0 read with. A device
        // whose file and whose attributes disagree about its own serial number
        // is a device nobody can commission.
        b.AppendFormat(CultureInfo.InvariantCulture, "vendor:        {0}\n", device.Vendor);
        b.AppendFormat(CultureInfo.InvariantCulture, "model:         {0}\n", device.Model);
        b.AppendFormat(CultureInfo.InvariantCulture, "version:       {0}\n", device.Version);
        b.AppendFormat(CultureInfo.InvariantCulture, "serial:        {0}\n", device.Serial);
        b.AppendFormat(CultureInfo.InvariantCulture, "address:       {0}\n", plant.Address);
        b.AppendFormat(CultureInfo.InvariantCulture, "master:        {0}\n", plant.Master);
        b.AppendFormat(
            CultureInfo.InvariantCulture, "breakers:      {0}\n", plant.Breakers.Count);
        b.AppendFormat(
            CultureInfo.InvariantCulture, "analog_inputs: {0}\n", plant.Analogs.Count);
        b.AppendFormat(
            CultureInfo.InvariantCulture, "counters:      {0}\n", plant.Counters.Count);

        return b.ToString();
    }

    /// <summary>The point list, which is what a commissioning engineer wants.</summary>
    private static string PointsFile(PlantConfig plant)
    {
        var b = new StringBuilder();
        b.Append("index  type            name\n");

        foreach (var br in plant.Breakers)
        {
            b.AppendFormat(
                CultureInfo.InvariantCulture,
                "{0,5}  binary          {1}\n", br.StatusIndex, br.Name);
        }

        foreach (var a in plant.Analogs)
        {
            b.AppendFormat(
                CultureInfo.InvariantCulture,
                "{0,5}  analog          {1}{2}\n",
                a.Index, a.Name, string.IsNullOrEmpty(a.Units) ? "" : " (" + a.Units + ")");
        }

        foreach (var c in plant.Counters)
        {
            b.AppendFormat(
                CultureInfo.InvariantCulture,
                "{0,5}  counter         {1}\n", c.Index, c.Name);
        }

        return b.ToString();
    }

    /// <summary>
    /// A YAML rendering of the running configuration, which is the file an
    /// engineer would expect to pull off a device and edit.
    /// </summary>
    private static string ConfigFile(PlantConfig plant)
    {
        var b = new StringBuilder();
        b.Append("# The running configuration of this simulated outstation.\n");
        b.Append("# Writing it back changes nothing: the simulator keeps what\n");
        b.Append("# a master sends so the transfer can be verified, and goes on\n");
        b.Append("# running the plant it started with.\n");
        b.AppendFormat(
            CultureInfo.InvariantCulture,
            "address: {0}\nmaster: {1}\n", plant.Address, plant.Master);

        if (plant.Breakers.Count > 0)
        {
            b.Append("breakers:\n");
            foreach (var br in plant.Breakers)
            {
                b.AppendFormat(
                    CultureInfo.InvariantCulture,
                    "  - {{status_index: {0}, control_index: {1}, name: \"{2}\"}}\n",
                    br.StatusIndex, br.ControlIndex, br.Name);
            }
        }

        if (plant.Analogs.Count > 0)
        {
            b.Append("analogs:\n");
            foreach (var a in plant.Analogs)
            {
                b.AppendFormat(
                    CultureInfo.InvariantCulture,
                    "  - {{index: {0}, name: \"{1}\", units: \"{2}\"}}\n",
                    a.Index, a.Name, a.Units);
            }
        }

        return b.ToString();
    }
}
