using BetterPetitPlanet.Perception;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Modules.MapScanner;

public static partial class MapSeamCompositor
{
    private static void ComputeShadingBasis(float x, float y, int w, int h, Span<double> basis)
    {
        double xn = (2.0 * x + 1.0) / w - 1.0;
        double yn = (2.0 * y + 1.0) / h - 1.0;
        double x2 = xn * xn;
        double y2 = yn * yn;
        basis[0] = xn;
        basis[1] = yn;
        basis[2] = x2;
        basis[3] = y2;
        basis[4] = x2 * x2;
        basis[5] = y2 * y2;
        basis[6] = x2 * x2 * x2;
        basis[7] = x2 * y2;
    }

    private static float[,]? FitViewportShading(
        IReadOnlyList<Mat> images,
        (int X, int Y)[] origins,
        IReadOnlyList<(int I, int J)> pairs,
        CancellationToken stop)
    {
        int h = images[0].Rows;
        int w = images[0].Cols;
        int stride = Math.Max(8, Math.Min(h, w) / 30);

        var smoothed = new Mat[images.Count];
        try
        {
            for (int k = 0; k < images.Count; k++)
            {
                smoothed[k] = new Mat();
                Cv2.Blur(images[k], smoothed[k], new Size(9, 9));
            }

            var designList = new List<double[]>(4096);
            var responseList = new List<double>(4096);
            Span<double> bA = stackalloc double[8];
            Span<double> bB = stackalloc double[8];

            foreach (var (i, j) in pairs)
            {
                stop.ThrowIfCancellationRequested();
                int dx = origins[j].X - origins[i].X;
                int dy = origins[j].Y - origins[i].Y;
                int x1 = Math.Max(5, dx + 5);
                int x2 = Math.Min(w - 5, w + dx - 5);
                int y1 = Math.Max(5, dy + 5);
                int y2 = Math.Min(h - 5, h + dy - 5);
                if (x1 >= x2 || y1 >= y2) continue;

                var smI = smoothed[i];
                var smJ = smoothed[j];
                var rawI = images[i];
                var rawJ = images[j];

                unsafe
                {
                    byte* smIPtr = smI.DataPointer;
                    byte* smJPtr = smJ.DataPointer;
                    byte* rawIPtr = rawI.DataPointer;
                    byte* rawJPtr = rawJ.DataPointer;
                    long smIStep = smI.Step();
                    long smJStep = smJ.Step();
                    long rawIStep = rawI.Step();
                    long rawJStep = rawJ.Step();

                    for (int y = y1; y < y2; y += stride)
                    {
                        int yj = y - dy;
                        byte* smIRow = smIPtr + y * smIStep;
                        byte* smJRow = smJPtr + yj * smJStep;
                        byte* rawIRow = rawIPtr + y * rawIStep;
                        byte* rawJRow = rawJPtr + yj * rawJStep;

                        for (int x = x1; x < x2; x += stride)
                        {
                            int xj = x - dx;
                            int offI = x * 3;
                            int offJ = xj * 3;

                            double a0 = smIRow[offI], a1 = smIRow[offI + 1], a2 = smIRow[offI + 2];
                            double b0 = smJRow[offJ], b1 = smJRow[offJ + 1], b2 = smJRow[offJ + 2];
                            double aLevel = a0 + a1 + a2;
                            double bLevel = b0 + b1 + b2;
                            if (aLevel <= 45 || bLevel <= 45) continue;
                            if (Math.Max(a0, Math.Max(a1, a2)) >= 250 || Math.Max(b0, Math.Max(b1, b2)) >= 250) continue;

                            double colorDiff = Math.Max(
                                Math.Abs(a0 * bLevel - b0 * aLevel),
                                Math.Max(Math.Abs(a1 * bLevel - b1 * aLevel), Math.Abs(a2 * bLevel - b2 * aLevel)));
                            if (colorDiff > 0.017 * aLevel * bLevel) continue;

                            double flatA = Math.Max(
                                Math.Abs(a0 - rawIRow[offI]),
                                Math.Max(Math.Abs(a1 - rawIRow[offI + 1]), Math.Abs(a2 - rawIRow[offI + 2])));
                            if (flatA >= 7.0) continue;

                            double flatB = Math.Max(
                                Math.Abs(b0 - rawJRow[offJ]),
                                Math.Max(Math.Abs(b1 - rawJRow[offJ + 1]), Math.Abs(b2 - rawJRow[offJ + 2])));
                            if (flatB >= 7.0) continue;

                            ComputeShadingBasis(x, y, w, h, bA);
                            ComputeShadingBasis(xj, yj, w, h, bB);
                            var row = new double[8];
                            for (int d = 0; d < 8; d++) row[d] = bA[d] - bB[d];
                            designList.Add(row);
                            responseList.Add(Math.Log(aLevel / bLevel));
                        }
                    }
                }
            }

            int n = responseList.Count;
            if (n < 200) return null;

            var weights = new double[n];
            Array.Fill(weights, 1.0);
            var paramVec = new double[8];
            var residuals = new double[n];
            double reg = Math.Max(0.01, n * 1e-6);

            using var normalMat = new Mat(8, 8, MatType.CV_64FC1);
            using var rhsMat = new Mat(8, 1, MatType.CV_64FC1);
            using var solMat = new Mat(8, 1, MatType.CV_64FC1);

            for (int iter = 0; iter < 5; iter++)
            {
                normalMat.SetTo(Scalar.All(0));
                rhsMat.SetTo(Scalar.All(0));

                var nArr = new double[8, 8];
                var rArr = new double[8];
                for (int s = 0; s < n; s++)
                {
                    double wt = weights[s];
                    double[] dRow = designList[s];
                    double obs = responseList[s];
                    for (int p = 0; p < 8; p++)
                    {
                        double wd = wt * dRow[p];
                        rArr[p] += wd * obs;
                        for (int q = p; q < 8; q++)
                            nArr[p, q] += wd * dRow[q];
                    }
                }
                for (int p = 0; p < 8; p++)
                {
                    nArr[p, p] += reg;
                    rhsMat.Set(p, 0, rArr[p]);
                    for (int q = 0; q < 8; q++)
                        normalMat.Set(p, q, q >= p ? nArr[p, q] : nArr[q, p]);
                }

                if (!Cv2.Solve(normalMat, rhsMat, solMat, DecompTypes.LU))
                    return null;

                for (int p = 0; p < 8; p++) paramVec[p] = solMat.Get<double>(p, 0);

                for (int s = 0; s < n; s++)
                {
                    double pred = 0;
                    double[] dRow = designList[s];
                    for (int p = 0; p < 8; p++) pred += dRow[p] * paramVec[p];
                    double res = responseList[s] - pred;
                    residuals[s] = Math.Abs(res);
                    weights[s] = Math.Min(1.0, 0.022 / Math.Max(Math.Abs(res), 1e-6));
                }
            }

            double medObs = Median(responseList.Select(Math.Abs).ToArray());
            double medRes = Median(residuals);

            var gain = new float[h, w];
            Span<double> b = stackalloc double[8];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    ComputeShadingBasis(x, y, w, h, b);
                    double dot = 0;
                    for (int p = 0; p < 8; p++) dot += b[p] * paramVec[p];
                    gain[y, x] = (float)Math.Clamp(Math.Exp(-dot), 0.84, 1.70);
                }
            }
            return gain;
        }
        finally
        {
            foreach (var m in smoothed) m?.Dispose();
        }
    }

    private static Mat ApplyGain(Mat image, float[,] gain)
    {
        int h = image.Rows;
        int w = image.Cols;
        var dst = new Mat(h, w, MatType.CV_8UC3);
        unsafe
        {
            byte* sPtr = image.DataPointer;
            byte* dPtr = dst.DataPointer;
            long sStep = image.Step();
            long dStep = dst.Step();
            for (int y = 0; y < h; y++)
            {
                byte* sRow = sPtr + y * sStep;
                byte* dRow = dPtr + y * dStep;
                for (int x = 0; x < w; x++)
                {
                    float g = gain[y, x];
                    int o = x * 3;
                    dRow[o] = (byte)Math.Clamp((int)Math.Round(sRow[o] * g), 0, 255);
                    dRow[o + 1] = (byte)Math.Clamp((int)Math.Round(sRow[o + 1] * g), 0, 255);
                    dRow[o + 2] = (byte)Math.Clamp((int)Math.Round(sRow[o + 2] * g), 0, 255);
                }
            }
        }
        return dst;
    }

    internal static double Median(double[] values)
    {
        if (values.Length == 0) return 0.0;
        Array.Sort(values);
        int mid = values.Length / 2;
        return (values.Length & 1) == 1 ? values[mid] : 0.5 * (values[mid - 1] + values[mid]);
    }
}
