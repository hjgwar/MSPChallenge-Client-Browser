using System.Reflection;
using FluentAssertions;
using MSPChallenge_Client_Browser.Models;
using MSPChallenge_Client_Browser.Services;
using Xunit;

namespace MSPChallenge.Tests.UnitTests;

public class WebSocketServiceTests
{
    /// <summary>Stands in for a Blazor circuit: holds posted work until it's told to run it.</summary>
    private sealed class QueueingContext : SynchronizationContext
    {
        public Queue<Action> Posted { get; } = new();

        public override void Post(SendOrPostCallback d, object? state) => Posted.Enqueue(() => d(state));
    }

    [Fact]
    public void Messages_AreHandledInOrderOnTheCircuit_EvenIfAHandlerFails()
    {
        var socket = new WebSocketService();
        var circuit = new QueueingContext();
        const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(WebSocketService).GetField("_dispatchContext", Private)!.SetValue(socket, circuit);
        var store = typeof(WebSocketService).GetMethod("StoreMessage", Private)!;
        var handled = new List<int>();
        socket.MessageReceived += _ => throw new InvalidOperationException("broken handler");
        socket.MessageReceived += msg => handled.Add(msg.Payload.GetProperty("n").GetInt32());

        foreach (var n in new[] { 1, 2 })
            store.Invoke(socket, [$$"""{ "header_name": "Game/Latest", "payload": { "n": {{n}} } }"""]);

        handled.Should().BeEmpty("the receiving thread must not run the handlers itself");
        while (circuit.Posted.TryDequeue(out var work))
            work();
        handled.Should().Equal(1, 2);
    }
}
