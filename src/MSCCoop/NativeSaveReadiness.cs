using System;

namespace MSCCoop;

// Monotonic, bounded approval. Once ready/failed it never re-runs a callback.
sealed class NativeSaveReadiness
{
    public enum Status { Waiting, Ready, Failed }
    readonly double began, deadline;
    public Status State { get; private set; }
    public string Error { get; private set; }
    public NativeSaveReadiness(double now, double timeout)
    {
        if (double.IsNaN(now) || double.IsInfinity(now) || double.IsNaN(timeout) || double.IsInfinity(timeout) || timeout <= 0 || timeout > 30)
            throw new ArgumentOutOfRangeException();
        began = now; deadline = now + timeout;
    }
    public Status Poll(double now, Func<bool> ready)
    {
        if (State != Status.Waiting) return State;
        if (double.IsNaN(now) || double.IsInfinity(now) || now < began || now >= deadline)
        { State = Status.Failed; Error = "Не завершены совместные операции с деталями. Повторите сохранение после их завершения."; return State; }
        try { if (ready == null || ready()) State = Status.Ready; }
        catch (Exception e) { State = Status.Failed; Error = "Проверка готовности сохранения: " + e.Message; }
        return State;
    }
}
