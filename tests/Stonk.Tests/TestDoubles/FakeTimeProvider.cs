namespace Stonk.Tests.TestDoubles;

public sealed class FakeTimeProvider : TimeProvider
{
    private DateTimeOffset _utcNow;

    public FakeTimeProvider(DateTimeOffset initialUtcNow)
    {
        _utcNow = initialUtcNow.ToUniversalTime();
    }

    public static FakeTimeProvider FromKst(int year, int month, int day, int hour, int minute, int second = 0)
    {
        var kst = new DateTimeOffset(year, month, day, hour, minute, second, TimeSpan.FromHours(9));
        return new FakeTimeProvider(kst.ToUniversalTime());
    }

    public override DateTimeOffset GetUtcNow() => _utcNow;

    public void SetUtcNow(DateTimeOffset utcNow) => _utcNow = utcNow.ToUniversalTime();

    public void SetKst(int year, int month, int day, int hour, int minute, int second = 0)
    {
        var kst = new DateTimeOffset(year, month, day, hour, minute, second, TimeSpan.FromHours(9));
        _utcNow = kst.ToUniversalTime();
    }

    public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
}
