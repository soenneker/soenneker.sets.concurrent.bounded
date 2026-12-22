using System;
using System.Linq;
using AwesomeAssertions;
using Soenneker.Tests.Unit;

namespace Soenneker.Sets.Concurrent.Bounded.Tests;

public sealed class BoundedConcurrentSetTests : UnitTest
{
    [Test]
    public void Empty_views_validate_keys_and_reflect_first_insert()
    {
        var set = new BoundedConcurrentSet<string>(32);
        var view = set.Values;
        view.Should().BeEmpty();
        set.ToArray().Should().BeEmpty();
        set.TryRemove("missing").Should().BeFalse();
        Action contains = () => set.Contains(null!);
        Action remove = () => set.TryRemove(null!);
        contains.Should().Throw<ArgumentNullException>();
        remove.Should().Throw<ArgumentNullException>();
        set.TryAdd("first").Should().BeTrue();
        view.Should().Equal("first");
    }

    [Test]
    public void Stale_generations_do_not_evict_a_reinserted_equivalent_key()
    {
        var set = new BoundedConcurrentSet<string>(2, trimStartOveragePercent: 0, comparer: StringComparer.OrdinalIgnoreCase);
        set.TryAdd("one");
        set.TryAdd("two");
        set.TryRemove("ONE");
        set.TryAdd("One");
        set.TryAdd("three");
        set.Contains("one").Should().BeTrue();
        set.Contains("two").Should().BeFalse();
        set.Contains("THREE").Should().BeTrue();
    }

    [Test]
    public void Values_reflects_changes_before_enumeration()
    {
        var set = new BoundedConcurrentSet<int>(10);
        set.TryAdd(1);
        var view = set.Values;
        set.TryRemove(1);
        set.TryAdd(2);
        view.Should().Equal(2);
    }

    [Test]
    public void Constructor_sets_MaxSize()
    {
        var set = new BoundedConcurrentSet<int>(42);

        set.MaxSize.Should().Be(42);
        set.ApproxCount.Should().Be(0);
    }

    [Test]
    public void TryAdd_adds_value_and_returns_true()
    {
        var set = new BoundedConcurrentSet<int>(10);

        bool added = set.TryAdd(1);

        added.Should().BeTrue();
        set.ApproxCount.Should().Be(1);
        set.Contains(1).Should().BeTrue();
    }

    [Test]
    public void TryAdd_duplicate_returns_false()
    {
        var set = new BoundedConcurrentSet<int>(10);
        set.TryAdd(1);

        bool addedAgain = set.TryAdd(1);

        addedAgain.Should().BeFalse();
        set.ApproxCount.Should().Be(1);
    }

    [Test]
    public void Contains_returns_true_when_value_exists()
    {
        var set = new BoundedConcurrentSet<string>(10);
        set.TryAdd("foo");

        set.Contains("foo").Should().BeTrue();
    }

    [Test]
    public void Contains_returns_false_when_value_missing()
    {
        var set = new BoundedConcurrentSet<string>(10);

        set.Contains("missing").Should().BeFalse();
    }

    [Test]
    public void TryRemove_removes_value_and_returns_true()
    {
        var set = new BoundedConcurrentSet<int>(10);
        set.TryAdd(1);

        bool removed = set.TryRemove(1);

        removed.Should().BeTrue();
        set.ApproxCount.Should().Be(0);
        set.Contains(1).Should().BeFalse();
    }

    [Test]
    public void TryRemove_missing_value_returns_false()
    {
        var set = new BoundedConcurrentSet<int>(10);

        set.TryRemove(1).Should().BeFalse();
    }

    [Test]
    public void ToArray_returns_snapshot_of_values()
    {
        var set = new BoundedConcurrentSet<int>(10);
        set.TryAdd(1);
        set.TryAdd(2);

        int[] arr = set.ToArray();

        arr.Should().HaveCount(2);
        arr.Should().Contain(1);
        arr.Should().Contain(2);
    }

    [Test]
    public void Values_contains_added_items()
    {
        var set = new BoundedConcurrentSet<int>(10);
        set.TryAdd(1);
        set.TryAdd(2);

        var values = set.Values.ToList();

        values.Should().HaveCount(2);
        values.Should().Contain(1);
        values.Should().Contain(2);
    }

    [Test]
    public void Constructor_maxSize_zero_throws()
    {
        Action act = () => _ = new BoundedConcurrentSet<int>(0);

        act.Should().Throw<ArgumentOutOfRangeException>()
            .WithParameterName("maxSize");
    }

    [Test]
    public void Constructor_maxSize_negative_throws()
    {
        Action act = () => _ = new BoundedConcurrentSet<int>(-1);

        act.Should().Throw<ArgumentOutOfRangeException>()
            .WithParameterName("maxSize");
    }

    [Test]
    public void Constructor_trimBatchSize_zero_throws()
    {
        Action act = () => _ = new BoundedConcurrentSet<int>(10, 0, trimBatchSize: 0);

        act.Should().Throw<ArgumentOutOfRangeException>()
            .WithParameterName("trimBatchSize");
    }

    [Test]
    public void Constructor_trimStartOveragePercent_negative_throws()
    {
        Action act = () => _ = new BoundedConcurrentSet<int>(10, trimStartOveragePercent: -1);

        act.Should().Throw<ArgumentOutOfRangeException>()
            .WithParameterName("trimStartOveragePercent");
    }

    [Test]
    public void Constructor_maxTrimWorkPerCall_zero_throws()
    {
        Action act = () => _ = new BoundedConcurrentSet<int>(10, maxTrimWorkPerCall: 0);

        act.Should().Throw<ArgumentOutOfRangeException>()
            .WithParameterName("maxTrimWorkPerCall");
    }

    [Test]
    public void Constructor_resyncAfterNoProgress_negative_throws()
    {
        Action act = () => _ = new BoundedConcurrentSet<int>(10, resyncAfterNoProgress: -1);

        act.Should().Throw<ArgumentOutOfRangeException>()
            .WithParameterName("resyncAfterNoProgress");
    }

    [Test]
    public void Constructor_queueOverageFactor_zero_throws()
    {
        Action act = () => _ = new BoundedConcurrentSet<int>(10, queueOverageFactor: 0);

        act.Should().Throw<ArgumentOutOfRangeException>()
            .WithParameterName("queueOverageFactor");
    }

    [Test]
    public void Add_multiple_items_approx_count_matches()
    {
        var set = new BoundedConcurrentSet<int>(100);

        for (var i = 0; i < 10; i++)
            set.TryAdd(i);

        set.ApproxCount.Should().Be(10);
        set.ToArray().Should().HaveCount(10);
    }

    [Test]
    public void Remove_then_add_same_value_succeeds()
    {
        var set = new BoundedConcurrentSet<int>(10);
        set.TryAdd(1);
        set.TryRemove(1);

        set.TryAdd(1).Should().BeTrue();
        set.Contains(1).Should().BeTrue();
        set.ApproxCount.Should().Be(1);
    }

    [Test]
    public void Queue_pruning_preserves_oldest_live_eviction_candidates()
    {
        var set = new BoundedConcurrentSet<int>(
            maxSize: 2,
            trimStartOveragePercent: 100,
            queueOverageFactor: 1);

        for (var i = 1; i <= 5; i++)
            set.TryAdd(i);

        set.ApproxCount.Should().Be(2);
        set.Contains(1).Should().BeFalse();
        set.Contains(2).Should().BeFalse();
        set.Contains(4).Should().BeTrue();
        set.Contains(5).Should().BeTrue();
    }
}
