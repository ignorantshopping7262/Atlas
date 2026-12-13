namespace Atlas;

internal sealed class ProgressMotion
{
    private double lastFrame;
    private double lastCompletion;
    private double rate;
    private int observed;
    public double Position { get; private set; }

    public void Reset(double seconds)
    {
        lastFrame = lastCompletion = seconds;
        rate = 0;
        observed = 0;
        Position = 0;
    }

    public void Advance(int completed, int total, bool running, bool succeeded, double seconds)
    {
        if (total == 0) return;
        var frame = Math.Clamp(seconds - lastFrame, 0, .1);
        lastFrame = seconds;
        if (completed > observed)
        {
            var sample = (completed - observed) / (total * Math.Max(.05, seconds - lastCompletion));
            rate = rate == 0 ? sample : .65 * rate + .35 * sample;
            observed = completed;
            lastCompletion = seconds;
        }

        var actual = (double)completed / total;
        var target = succeeded ? 1 : Math.Min(.995, actual);
        // A burst spends its lead quickly. In the tail, the remaining lead feeds the bar for longer.
        var recentRate = rate * Math.Exp(-(seconds - lastCompletion) / 1.2);
        var timeConstant = running ? Math.Clamp(.28 / Math.Sqrt(Math.Max(.01, recentRate)), .26, 2.4) : .075;
        var distance = target - Position;
        if (distance <= 0) return;
        var movement = distance * (1 - Math.Exp(-frame / timeConstant));
        Position = !running && distance < .001 ? target : Position + movement;
    }
}
