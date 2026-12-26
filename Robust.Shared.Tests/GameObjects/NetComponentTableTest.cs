// Mono Start
using NUnit.Framework;
using Robust.Shared.GameObjects;

namespace Robust.Shared.Tests.GameObjects;

[TestFixture]
internal sealed class NetComponentTableTest
{
    [Test]
    public void CollisionChainsAndReusedSlotsKeepTheirOrder()
    {
        var table = new NetComponentTable();
        var expected = new Dictionary<ushort, IComponent>();
        var publicView = new NetComponentEnumerable(table);
        table.EnsureCapacity(7);

        void Add(ushort id)
        {
            var component = new MetaDataComponent();
            table.Add(id, component);
            expected.Add(id, component);
        }

        void Check()
        {
            Assert.That(table.Count, Is.EqualTo(expected.Count));
            Assert.That(table.Keys, Is.EqualTo(expected.Keys));
            Assert.That(table.Values, Is.EqualTo(expected.Values));
            var list = new List<ushort>();
            foreach (var (id, component) in publicView)
            {
                Assert.That(component, Is.SameAs(expected[id]));
                Assert.That(table[id], Is.SameAs(component));
                list.Add(id);
            }
            Assert.That(list, Is.EqualTo(expected.Keys));
        }

        foreach (ushort id in new ushort[] { 0, 7, 14, 21, 28, 1, 2 })
            Add(id);
        Check();
        Assert.Throws<ArgumentException>(() => table.Add(7, new MetaDataComponent()));
        foreach (ushort id in new ushort[] { 14, 0, 28 })
        {
            Assert.That(table.Remove(id), Is.True);
            expected.Remove(id);
            Assert.That(table.Remove(id), Is.False);
            Assert.That(table.ContainsKey(id), Is.False);
            Assert.Throws<KeyNotFoundException>(() => _ = table[id]);
            Check();
        }

        table.EnsureCapacity(17);
        foreach (ushort id in new ushort[] { 65535, 0, 17, 34, 51, 68, 85, 102, 119, 136, 153, 170, 187, 204 })
        {
            Add(id);
            Check();
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void EnumerationAllowsRemovalButRejectsAddition(bool legacy)
    {
        var table = new NetComponentTable();
        var dictionary = new Dictionary<ushort, IComponent>();
        var view = legacy ? new NetComponentEnumerable(dictionary) : new NetComponentEnumerable(table);
        for (ushort i = 0; i < 3; i++)
        {
            var comp = new MetaDataComponent();
            table.Add(i, comp);
            dictionary.Add(i, comp);
        }

        var first = view.GetEnumerator();
        var second = first;
        Assert.That(first.MoveNext(), Is.True);
        table.Remove(1);
        dictionary.Remove(1);
        Assert.That(first.MoveNext(), Is.True);
        Assert.That(first.Current.netId, Is.EqualTo(2));
        Assert.That(second.MoveNext(), Is.True);
        Assert.That(second.Current.netId, Is.Zero);
        Assert.That(first.MoveNext(), Is.False);
        table.Add(1, new MetaDataComponent());
        dictionary.Add(1, new MetaDataComponent());
        Assert.Throws<InvalidOperationException>(() => second.MoveNext());
    }

    [Test]
    public void EveryNetworkIdFits()
    {
        var table = new NetComponentTable();
        var component = new MetaDataComponent();
        for (var i = 0; i <= ushort.MaxValue; i++)
            table.Add((ushort) i, component);

        Assert.That(table.Count, Is.EqualTo(65536));
        Assert.That(table.Remove(ushort.MaxValue), Is.True);
        Assert.That(table.Remove(0), Is.True);
        var replacement = new MetaDataComponent();
        table.Add(ushort.MaxValue, replacement);
        table.Add(0, component);
        Assert.That(table[ushort.MaxValue], Is.SameAs(replacement));
        Assert.That(table[0], Is.SameAs(component));
        Assert.Throws<ArgumentException>(() => table.Add(0, component));
        Assert.That(table.Count, Is.EqualTo(65536));
    }
}
// Mono End
