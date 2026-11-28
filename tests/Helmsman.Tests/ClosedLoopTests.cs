using System;
using System.Collections.Generic;
using Helmsman.Core;
using Helmsman.Wheel;
using Xunit;

namespace Helmsman.Tests
{
    // Simulates the whole loop with a crude geared wheel (inertia, viscous drag, static friction) and Valheim's rudder.
    public class ClosedLoopTests
    {
        private const float WheelDt = 0.002f;
        private const float GameDt = 0.02f;
        private const float FullDeg = 450f;
        // USB and driver latency between computing a force and the wheel feeling it (4 × 2 ms).
        private const int OutputDelayTicks = 4;

        internal sealed class Sim
        {
            public readonly HelmController Helm;
            public readonly ForceModel Force = new ForceModel(new WheelSettings());
            public float Rudder, WheelAngle, WheelVelocity;
            // Forward speed in m/s, for the return-to-center pull.
            public float ShipSpeed = 8f;
            private readonly float _rudderSpeed;
            private float _target, _targetVelocity, _gameClock;
            private bool _newSample;
            private readonly Queue<float> _outputDelay = new Queue<float>(new float[OutputDelayTicks]);

            // returnToCenter: the tiller's pull at full rudder, or 0 for none.
            public Sim(float rudder, float rudderSpeed = 0.5f, float returnToCenter = 0f)
            {
                Helm = new HelmController(new HelmSettings { DegreesAtFullRudder = FullDeg, ReturnToCenter = returnToCenter > 0f, ReturnToCenterForce = returnToCenter });
                _rudderSpeed = rudderSpeed;
                Rudder = rudder;
                WheelAngle = rudder * FullDeg;
                Helm.WheelTargetFor(Rudder, 0f, _rudderSpeed, out _target, out _targetVelocity);
                Force.Reset(_target, _targetVelocity);
            }

            // hand: extra torque from the player's hands, in the same units as force feedback.
            public void Run(float seconds, float keyboard = 0f, float hand = 0f, bool center = false)
            {
                for (float t = 0; t < seconds; t += WheelDt)
                {
                    _gameClock += WheelDt;
                    if (_gameClock >= GameDt)
                    {
                        _gameClock -= GameDt;
                        Helm.Step(new HelmInput { WheelDegrees = WheelAngle, WheelVelocity = WheelVelocity, Rudder = Rudder, RudderSpeed = _rudderSpeed, DeltaTime = GameDt, ManualX = keyboard, CenterPressed = center }, out float x, out _);
                        center = false;
                        float input = ShipRudder.Input(Rudder, x);
                        Rudder = ShipRudder.Apply(Rudder, x, _rudderSpeed, GameDt);
                        Helm.WheelTargetFor(Rudder, input, _rudderSpeed, out _target, out _targetVelocity);
                        _newSample = true;
                    }
                    Helm.ReturnToCenterFor(ShipSpeed, out float returnPerDegree, out float returnFriction);
                    float force = Force.Step(WheelDt, WheelAngle, WheelVelocity, _target, _targetVelocity, _newSample, 0.7f, returnPerDegree, returnFriction);
                    _newSample = false;
                    _outputDelay.Enqueue(force);
                    StepWheel(_outputDelay.Dequeue() + hand);
                }
            }

            // Fitted to push-and-coast measurements of a G29 (WheelTest coast).
            private void StepWheel(float force)
            {
                const float degPerSecSqPerForce = 12000f, drag = 1f, staticFriction = 0.17f, kineticFriction = 0.08f;
                if (Math.Abs(WheelVelocity) < 1f && Math.Abs(force) < staticFriction)
                {
                    WheelVelocity = 0f;
                    return;
                }
                float friction = Math.Sign(WheelVelocity != 0f ? WheelVelocity : force) * kineticFriction;
                float velocity = WheelVelocity + ((force - friction) * degPerSecSqPerForce - drag * WheelVelocity) * WheelDt;
                // Friction stops the wheel; it can't push it back the other way.
                if (WheelVelocity != 0f && Math.Sign(velocity) != Math.Sign(WheelVelocity) && Math.Abs(force) < staticFriction) velocity = 0f;
                WheelVelocity = velocity;
                WheelAngle += WheelVelocity * WheelDt;
            }
        }

        [Theory]
        [InlineData(0.3f)]
        [InlineData(1f)]
        [InlineData(2.5f)]
        public void AfterKeyboardRelease_RudderStops(float pressSeconds)
        {
            var sim = new Sim(0f);
            sim.Run(pressSeconds, keyboard: 1f);
            sim.Run(1f);
            float settled = sim.Rudder;
            sim.Run(2f);
            Assert.True(Math.Abs(sim.Rudder - settled) * FullDeg < 1f, $"rudder drifted {(sim.Rudder - settled) * FullDeg:0.0}° after release");
            Assert.True(Math.Abs(sim.WheelAngle - sim.Rudder * FullDeg) < 3f, "wheel should rest at the rudder");
        }

        [Fact]
        public void KeyboardWhileHoldingWheel_WheelSteersRightAfterRelease()
        {
            // Hands push against the force feedback during the keypress, then keep turning the wheel the other way.
            var sim = new Sim(0f);
            sim.Run(1f, keyboard: 1f, hand: -0.5f);
            float released = sim.Rudder;
            sim.Run(0.3f, hand: -0.5f);
            Assert.True(sim.Helm.Synced, "the held wheel should take over");
            Assert.True(sim.Rudder < released, "the rudder should follow the held wheel");
        }

        [Theory]
        [InlineData(0.3f, 0.4f)]
        [InlineData(1f, 0.4f)]
        [InlineData(0.5f, 0.9f)]
        public void AfterLettingGoOfTurningWheel_RudderStops(float handSeconds, float handForce)
        {
            // A wheel turned faster than the rudder is only lightly held back, so the rudder catches up after letting go, then both stop.
            var sim = new Sim(0f);
            sim.Run(handSeconds, hand: handForce);
            sim.Run(5f);
            float settled = sim.Rudder;
            sim.Run(2f);
            Assert.True(Math.Abs(sim.Rudder - settled) * FullDeg < 1f, $"rudder drifted {(sim.Rudder - settled) * FullDeg:0.0}° after letting go");
            Assert.True(Math.Abs(sim.WheelAngle - sim.Rudder * FullDeg) < 5f, "wheel should rest at the rudder");
        }

        [Fact]
        public void LettingGoOfFastWheel_CoastsOnlyALittle()
        {
            var sim = new Sim(0f);
            sim.Run(0.3f, hand: 0.4f);
            float released = sim.WheelAngle;
            sim.Run(5f);
            Assert.True(sim.WheelAngle - released < 45f, $"wheel coasted {sim.WheelAngle - released:0}° past where it was let go");
        }

        [Theory]
        [InlineData(0.5f, 0.6f)]
        [InlineData(1f, 0.6f)]
        [InlineData(2f, 0.6f)]
        [InlineData(0.5f, -0.6f)]
        [InlineData(1f, -0.6f)]
        [InlineData(2f, -1f)]
        [InlineData(3f, 1f)]
        [InlineData(3f, -1f)]
        // These used to finish centering with the wheel still spinning, which then dragged the rudder off again.
        [InlineData(1f, 1f)]
        [InlineData(2f, 0.2f)]
        [InlineData(3f, 0.6f)]
        [InlineData(1f, 0.05f)]
        public void CenterButton_BringsRudderAndWheelHome(float rudderSpeed, float startRudder)
        {
            var sim = new Sim(startRudder, rudderSpeed);
            sim.Run(0.1f, center: true);
            sim.Run(4f);
            // Within 6° of wheel is ~0.4° of actual rudder (Valheim's rudder turns ±30°); friction stops the wheel a little short.
            Assert.True(Math.Abs(sim.Rudder) * FullDeg < 6f, $"rudder stopped at {sim.Rudder * FullDeg:0.0}°");
            Assert.True(Math.Abs(sim.WheelAngle) < 6f, $"wheel stopped at {sim.WheelAngle:0.0}°");
        }

        [Theory]
        [InlineData(0.5f, 0.6f)]
        [InlineData(1f, 1f)]
        [InlineData(1f, -1f)]
        [InlineData(2f, -0.6f)]
        public void CenterButton_GrippingTheWheelCancels(float rudderSpeed, float startRudder)
        {
            // Hands hold back nearly as hard as the force feedback pulls, so the wheel only creeps.
            var sim = new Sim(startRudder, rudderSpeed);
            sim.Run(0.02f, center: true);
            for (int i = 0; i < 50 && sim.Helm.Centering; i++) sim.Run(0.02f, hand: 0.6f * Math.Sign(startRudder));
            Assert.False(sim.Helm.Centering);
            sim.Run(0.2f, hand: 0.6f * Math.Sign(startRudder));
            Assert.True(sim.Helm.Synced, "the held wheel was still being pulled to the rudder");
            sim.Run(1f);
            Assert.True(Math.Abs(sim.Rudder) > Math.Abs(startRudder) * 0.4f, $"rudder kept centering to {sim.Rudder * FullDeg:0.0}°");
            // The wheel steers from where it was held, rather than being pulled to wherever the rudder stopped.
            Assert.True(Math.Abs(sim.Rudder * FullDeg - sim.WheelAngle) < 10f, $"rudder {sim.Rudder * FullDeg:0.0}° but wheel held at {sim.WheelAngle:0.0}°");
        }

        [Theory]
        [InlineData(0.5f, 0.7f, 0.1f)]
        [InlineData(0.5f, -0.7f, 0.1f)]
        [InlineData(1f, 0.3f, 0.05f)]
        [InlineData(1f, -0.3f, 0.2f)]
        [InlineData(2f, 1f, 0.1f)]
        public void ReturnToCenter_ReleasedWheelDriftsHome(float rudderSpeed, float startRudder, float strength)
        {
            var sim = new Sim(startRudder, rudderSpeed, strength);
            sim.Run(4f);
            // Within 15° of wheel is 1° of Valheim's ±30° rudder.
            Assert.True(Math.Abs(sim.Rudder) * FullDeg < 15f, $"rudder stopped at {sim.Rudder * FullDeg:0.0}°");
            Assert.True(Math.Abs(sim.WheelAngle - sim.Rudder * FullDeg) < 10f, $"wheel {sim.WheelAngle:0.0}° left the rudder at {sim.Rudder * FullDeg:0.0}°");
            Assert.False(sim.Helm.Centering);
        }

        [Fact]
        public void ReturnToCenter_StandingStill_StaysPut()
        {
            var sim = new Sim(0.5f, returnToCenter: 0.2f) { ShipSpeed = 0f };
            sim.Run(3f);
            Assert.Equal(0.5f, sim.Rudder, 2);
        }

        [Fact]
        public void ReturnToCenter_SlowShip_PullsButDoesNotMoveTheWheel()
        {
            // Too slow for the water to turn the wheel against its gearbox.
            var sim = new Sim(0.5f, returnToCenter: 0.1f) { ShipSpeed = 0.5f };
            sim.Run(3f);
            Assert.True(Math.Abs(sim.Rudder - 0.5f) * FullDeg < 10f, $"rudder moved to {sim.Rudder * FullDeg:0.0}°");
        }

        [Fact]
        public void ReturnToCenter_KeyboardTurnThenRelease_SettlesHome()
        {
            var sim = new Sim(0f, returnToCenter: 0.1f);
            sim.Run(1f, keyboard: 1f);
            Assert.True(sim.Rudder > 0.2f);
            sim.Run(5f);
            Assert.True(Math.Abs(sim.Rudder) * FullDeg < 15f, $"rudder stopped at {sim.Rudder * FullDeg:0.0}°");
        }

        [Fact]
        public void HandsOff_EverythingStaysPut()
        {
            var sim = new Sim(0.3f);
            sim.Run(3f);
            Assert.Equal(0.3f, sim.Rudder, 3);
            Assert.Equal(0.3f * FullDeg, sim.WheelAngle, 0);
        }
    }
}
