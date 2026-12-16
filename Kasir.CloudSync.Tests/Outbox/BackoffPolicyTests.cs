using System;
using NUnit.Framework;
using FluentAssertions;
using Kasir.CloudSync.Outbox;

namespace Kasir.CloudSync.Tests.Outbox
{
    [TestFixture]
    public class BackoffPolicyTests
    {
        [Test]
        public void Zero_Failures_Returns_Base_Interval()
        {
            BackoffPolicy.Delay(0).TotalSeconds.Should().Be(BackoffPolicy.DefaultBaseIntervalSeconds);
        }

        [Test]
        public void MaxBackoff_Is_60_Seconds_So_A_Reconnected_Till_Catches_Up_Within_A_Minute()
        {
            BackoffPolicy.MaxBackoffSeconds.Should().Be(60);
        }

        [Test]
        public void Doubles_Each_Failure_Until_Max()
        {
            BackoffPolicy.Delay(1).TotalSeconds.Should().Be(60);
            BackoffPolicy.Delay(2, baseIntervalSeconds: 5).TotalSeconds.Should().Be(20);
            BackoffPolicy.Delay(3, baseIntervalSeconds: 5).TotalSeconds.Should().Be(40);
            BackoffPolicy.Delay(4, baseIntervalSeconds: 5).TotalSeconds.Should().Be(60, "80 s is capped");
        }

        [Test]
        public void Caps_At_MaxBackoffSeconds()
        {
            BackoffPolicy.Delay(2).TotalSeconds.Should().Be(BackoffPolicy.MaxBackoffSeconds);
            BackoffPolicy.Delay(20).TotalSeconds.Should().Be(BackoffPolicy.MaxBackoffSeconds);
            BackoffPolicy.Delay(1000).TotalSeconds.Should().Be(BackoffPolicy.MaxBackoffSeconds);
        }

        [Test]
        public void A_Base_Interval_Above_The_Cap_Is_Kept_Not_Shortened()
        {
            BackoffPolicy.Delay(0, baseIntervalSeconds: 300).TotalSeconds.Should().Be(300);
            BackoffPolicy.Delay(4, baseIntervalSeconds: 300).TotalSeconds.Should().Be(300);
        }

        [Test]
        public void A_Permanent_Error_Keeps_A_Long_Calm_Interval_Far_Above_The_Transient_Cap()
        {
            BackoffPolicy.PermanentErrorSeconds.Should().Be(600);
            BackoffPolicy.PermanentErrorSeconds.Should().BeGreaterThan(BackoffPolicy.MaxBackoffSeconds);
        }

        [Test]
        public void Negative_Failures_Treated_As_Zero()
        {
            BackoffPolicy.Delay(-3).TotalSeconds.Should().Be(BackoffPolicy.DefaultBaseIntervalSeconds);
        }

        [Test]
        public void Custom_BaseInterval_Honored()
        {
            BackoffPolicy.Delay(0, baseIntervalSeconds: 10).TotalSeconds.Should().Be(10);
            BackoffPolicy.Delay(2, baseIntervalSeconds: 10).TotalSeconds.Should().Be(40);
            BackoffPolicy.Delay(3, baseIntervalSeconds: 10).TotalSeconds.Should().Be(60, "80 s is capped");
        }
    }
}
