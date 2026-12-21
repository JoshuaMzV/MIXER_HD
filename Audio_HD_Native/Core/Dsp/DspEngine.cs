using System;
using System.Collections.Generic;

namespace Audio_HD.Core.Dsp
{
    public struct FreqPoint
    {
        public double FrequencyHz { get; set; }
        public double GainDb { get; set; }

        public FreqPoint(double freq, double gain)
        {
            FrequencyHz = freq;
            GainDb = gain;
        }
    }

    public static class DspEngine
    {
        public static double CalculatePeakingGain(double freq, double centerFreq, double gainDb, double q)
        {
            if (gainDb == 0 || freq <= 0 || centerFreq <= 0) return 0.0;
            double octaves = Math.Log2(freq / centerFreq);
            double bandwidth = 1.0 / Math.Max(q, 0.1);
            double attenuation = Math.Exp(-0.5 * Math.Pow(octaves / (bandwidth * 0.5), 2));
            return gainDb * attenuation;
        }

        public static double CalculateHighPassGain(double freq, double cutoffFreq, double slopeDbOct = 12.0)
        {
            if (freq >= cutoffFreq) return 0.0;
            if (freq <= 0) return -60.0;
            double octavesBelow = Math.Log2(cutoffFreq / Math.Max(freq, 1.0));
            return -Math.Min(60.0, octavesBelow * slopeDbOct);
        }

        public static double CalculateHighShelfGain(double freq, double shelfFreq, double gainDb)
        {
            if (freq >= shelfFreq) return gainDb;
            double transition = Math.Max(0.0, 1.0 - Math.Log2(shelfFreq / Math.Max(freq, 1.0)));
            return gainDb * transition;
        }

        public static List<FreqPoint> CalculateFrequencyCurve(IEnumerable<Profiles.EqBand> bands, int samplePoints = 120)
        {
            double minFreq = 20.0;
            double maxFreq = 20000.0;
            var points = new List<FreqPoint>(samplePoints);

            for (int i = 0; i < samplePoints; i++)
            {
                double factor = (double)i / (samplePoints - 1);
                double freq = minFreq * Math.Pow(maxFreq / minFreq, factor);
                double totalGain = 0.0;

                foreach (var band in bands)
                {
                    if (band.Type == "highpass")
                    {
                        totalGain += CalculateHighPassGain(freq, band.Freq);
                    }
                    else if (band.Type == "highshelf")
                    {
                        if (freq >= band.Freq) totalGain += band.GainDb;
                        else
                        {
                            double transition = Math.Max(0.0, 1.0 - Math.Log2(band.Freq / Math.Max(freq, 1.0)));
                            totalGain += band.GainDb * transition;
                        }
                    }
                    else
                    {
                        totalGain += CalculatePeakingGain(freq, band.Freq, band.GainDb, band.Q);
                    }
                }

                points.Add(new FreqPoint(freq, totalGain));
            }

            return points;
        }

        public static (double outputDb, double gainReductionDb) ComputeCompressorOutput(double inputDb, double thresholdDb, double ratio, double makeupGainDb)
        {
            if (ratio <= 1.0 || inputDb <= thresholdDb)
            {
                return (inputDb + makeupGainDb, 0.0);
            }

            double overshoot = inputDb - thresholdDb;
            double compressedOvershoot = overshoot / ratio;
            double outputDb = thresholdDb + compressedOvershoot + makeupGainDb;
            double gainReduction = overshoot - compressedOvershoot;
            return (outputDb, gainReduction);
        }
    }
}
