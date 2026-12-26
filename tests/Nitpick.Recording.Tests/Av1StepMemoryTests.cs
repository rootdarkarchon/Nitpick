using Nitpick.Recording.Clips;
using NUnit.Framework;

namespace Nitpick.Recording.Tests;

public sealed class Av1StepMemoryTests
{
    private static readonly Av1Step Guess = new(64, 16, IsCertain: false);
    private static readonly Av1Step Real = new(2, 2, IsCertain: true);

    [Test]
    public void Confirm_AfterAnUncertainAnswer_FindsTheRealOne()
    {
        var answers = new Queue<Av1Step>([Guess, Guess, Real]);
        var memory = new Av1StepMemory(answers.Dequeue);

        memory.Confirm();
        Assert.That(memory.Get(), Is.EqualTo(Guess));
        memory.Confirm();
        Assert.That(memory.Get(), Is.EqualTo(Guess));
        memory.Confirm();
        Assert.That(memory.Get(), Is.EqualTo(Real));
    }

    [Test]
    public void Last_BeforeTheFirstAnswer_IsNullWithoutAsking()
    {
        var memory = new Av1StepMemory(() => Real);

        Assert.That(memory.Last, Is.Null);
        memory.Confirm();
        Assert.That(memory.Last, Is.EqualTo(Real));
    }

    [Test]
    public void Confirm_CertainAnswer_IsKept()
    {
        var answers = new Queue<Av1Step>([Real]);
        var memory = new Av1StepMemory(answers.Dequeue);

        memory.Confirm();
        memory.Confirm();

        Assert.That(memory.Get(), Is.EqualTo(Real));
    }

    [Test]
    public void Get_UncertainAnswer_DoesNotAskAgain()
    {
        var answers = new Queue<Av1Step>([Guess]);
        var memory = new Av1StepMemory(answers.Dequeue);

        Assert.That(memory.Get(), Is.EqualTo(Guess));
        Assert.That(memory.Get(), Is.EqualTo(Guess));
    }

    [Test]
    public void Get_WhileConfirming_ReturnsTheLastAnswerAtOnce()
    {
        using var started = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        bool first = true;
        var memory = new Av1StepMemory(() =>
        {
            if (first)
            {
                first = false;
                return Guess;
            }

            started.Set();
            finish.Wait();
            return Real;
        });
        memory.Get();
        Task confirming = Task.Run(memory.Confirm);
        started.Wait();

        Task<Av1Step> asked = Task.Run(memory.Get);
        bool returned = asked.Wait(TimeSpan.FromSeconds(5));
        finish.Set();
        confirming.Wait();

        Assert.That(returned, Is.True);
        Assert.That(asked.Result, Is.EqualTo(Guess));
        Assert.That(memory.Get(), Is.EqualTo(Real));
    }
}
