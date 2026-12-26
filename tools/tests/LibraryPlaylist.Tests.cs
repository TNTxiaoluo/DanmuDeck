namespace BiliXbox.Controls
{
    public static class LibraryPlaylistTests
    {
        private static int checks;
        private static void Check(bool value, string name) { if (!value) throw new Exception(name); checks++; }
        private static Models.AccountLibraryItem Item(string bvid, bool playable = true)
            => new Models.AccountLibraryItem { Key = "fav:1:" + bvid, Bvid = bvid, Title = "T" + bvid, IsPlayable = playable };

        public static string Run()
        {
            var first = new Models.AccountLibraryPage { Items = new[] { Item("a"), Item("dead", false), Item("b") }, HasMore = true, NextPage = 2, Total = 5 };
            var list = new LibraryPlaylist(LibraryPlaylistKind.Favorites, 1, "默认收藏夹", 9, new[] { first });
            Check(list.Order("a").SequenceEqual(new[] { "a", "b" }), "Invalid favorites are skipped");
            var order = new PlaylistOrder();
            Check(order.Next(list.Key, list.Order("a"), "a") == "b", "Sequential next");
            Check(order.Next(list.Key, list.Order("b"), "b") == null, "Loaded part ends at the last entry");
            Check(order.Next(list.Key, list.Order("b"), "b", true) == "a", "List loop wraps to the first entry");
            list.Append(new Models.AccountLibraryPage { Items = new[] { Item("b"), Item("c") }, HasMore = false, NextPage = 3, Total = 5 });
            Check(!list.HasMore && list.Order("b").SequenceEqual(new[] { "a", "b", "c" }), "Next page appends without duplicates");
            Check(order.Next(list.Key, list.Order("b"), "b") == "c", "Queue continues into the next page");
            var video = new Models.VideoDetail { Bvid = "b", Title = "B", Parts = new[] { new Models.VideoPart { Cid = 1, Page = 1, Title = "一" }, new Models.VideoPart { Cid = 2, Page = 2, Title = "二" } } };
            var entries = list.BuildEntries(video);
            Check(entries.Count == 4 && entries[1].Page == 1 && entries[2].Page == 2 && entries[3].Bvid == "c", "Playing video expands into its parts");

            var watch = new LibraryPlaylist(LibraryPlaylistKind.WatchLater, 0, "稍后再看", 9,
                new[] { new Models.AccountLibraryPage { Items = new[] { Item("x"), Item("y"), Item("z") } } });
            watch.MarkFinished("x");
            Check(watch.Order("x").SequenceEqual(new[] { "x", "y", "z" }), "Finished entry stays while it is playing");
            Check(watch.Order("y").SequenceEqual(new[] { "y", "z" }), "Finished entry leaves the queue afterwards");
            Check(watch.Key == "watchlater" && list.Key == "fav:1", "Queue keys");

            var shuffle = new PlaylistOrder(new Random(3)) { Shuffle = true };
            var all = new[] { "p0", "p1", "p2", "p3", "p4" };
            string current = "p2"; var seen = new List<string>();
            for (int i = 0; i < 4; ++i)
            {
                string peek = shuffle.Next("k", all, current);
                Check(shuffle.Next("k", all, current) == peek, "Peeking twice gives the same pick");
                seen.Add(peek); current = peek;
            }
            Check(seen.Distinct().Count() == 4 && !seen.Contains("p2"), "A round never repeats");
            Check(shuffle.RoundExhausted("k", all, current), "Round exhausted after every entry");
            Check(shuffle.Next("k", all, current) == null, "Without list loop a shuffle round ends");
            string again = shuffle.Next("k", all, current, true);
            Check(again != null && again != current, "List loop reshuffles a new round after the last entry");
            var large = Enumerable.Range(0, 60).Select(i => "v" + i).ToArray();
            var firstPicks = new HashSet<string>();
            for (int seed = 0; seed < 2000; ++seed)
                firstPicks.Add(new PlaylistOrder(new Random(seed)) { Shuffle = true }.Next("w", large, "v30"));
            Check(firstPicks.Count == 59 && !firstPicks.Contains("v30"), "Every other entry, near or far, can be drawn");
            for (int seed = 0; seed < 20; ++seed)
            {
                var wide = new PlaylistOrder(new Random(seed)) { Shuffle = true };
                string playing = "v30"; var round = new List<string> { playing };
                for (int i = 0; i < 59; ++i)
                {
                    string next = wide.Next("w", large, playing);
                    round.Add(next); playing = next;
                }
                Check(round.Distinct().Count() == 60, "A round plays every entry once");
            }
            shuffle.Shuffle = false;
            Check(shuffle.Next("k", all, "p3") == "p4", "Switching back to sequential keeps the playing entry");
            return "PASS: " + checks + " favorites / 稍后再看 queue and shuffle assertions.";
        }
    }
}
