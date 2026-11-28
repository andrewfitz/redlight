using System.Globalization;
using Redlight.MhcLab;

try
{
    switch (args)
    {
        case ["generate", var template, var ramp, var output]:
            var profile = IccProfile.Read(template);
            var samples = new List<double>();
            foreach (var line in File.ReadLines(ramp))
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                if (samples.Count == 4096 ||
                    !double.TryParse(line, NumberStyles.Float, CultureInfo.InvariantCulture, out var sample))
                    throw new InvalidDataException("Expected at most 4096 samples, one decimal number per line.");
                samples.Add(sample);
            }

            var name = Path.GetFileNameWithoutExtension(output);
            if (!Path.GetExtension(output).Equals(".icc", StringComparison.OrdinalIgnoreCase) ||
                !name.StartsWith("Redlight-HDR-Lab-", StringComparison.Ordinal) ||
                name.Length is < 18 or > 64 || name.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '-'))
                throw new InvalidDataException("Name the output Redlight-HDR-Lab-<unique-run>.icc (ASCII letters, digits and hyphens).");

            var result = profile.WithRamp(samples, name);
            using (var stream = new FileStream(output, FileMode.CreateNew, FileAccess.Write))
                stream.Write(result);
            Console.WriteLine($"Wrote {output}");
            break;
        case ["validate", var path]:
            var candidate = IccProfile.Read(path);
            var (count, minimum, peak, fullFrame) = candidate.Validate();
            Console.WriteLine(FormattableString.Invariant(
                $"Valid neutral lab profile. LUT samples: {count}. Luminance (nits): minimum {minimum:F5}, peak {peak:F4}, full-frame {fullFrame:F4}."));
            break;
        case ["status", var targetAdapterLuid, var sourceId]:
            return DisplayProfileStatus.Print(targetAdapterLuid, sourceId);
        default:
            Console.Error.WriteLine("""
                redlight-mhc-lab generate <measured-template.icc> <normalized-ramp.txt> <Redlight-HDR-Lab-run.icc>
                redlight-mhc-lab validate <lab.icc>
                redlight-mhc-lab status <targetAdapterLuid> <sourceId>
                """);
            return 2;
    }
    return 0;
}
catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException
    or ArgumentException or EntryPointNotFoundException)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}
