using System;
using System.Collections.Generic;

namespace BiliXbox.Models
{
    public sealed class MessageUnread
    {
        public int Replies { get; set; }
        public int Likes { get; set; }
        public int At { get; set; }
        public int PrivateMessages { get; set; }
        public int Total => Replies + Likes + At + PrivateMessages;
    }

    // One row of 回复我的 / 收到的赞 / 新增粉丝.
    public sealed class MessageFeedItem
    {
        public long Id { get; set; }
        public long UserMid { get; set; }
        public string UserName { get; set; } = "";
        public string Text { get; set; } = "";
        public string Context { get; set; } = "";
        public string Bvid { get; set; } = "";
        public DateTimeOffset? Time { get; set; }
    }

    public sealed class MessageFeedPage
    {
        public IReadOnlyList<MessageFeedItem> Items { get; set; } = Array.Empty<MessageFeedItem>();
        public bool HasMore { get; set; }
        public long CursorId { get; set; }
        public long CursorTime { get; set; }
    }

    public sealed class PrivateSession
    {
        public long TalkerMid { get; set; }
        public string Name { get; set; } = "";
        public int Unread { get; set; }
        public string LastText { get; set; } = "";
        public DateTimeOffset? Time { get; set; }
    }

    public sealed class PrivateMessage
    {
        public long SenderMid { get; set; }
        public string Text { get; set; } = "";
        public DateTimeOffset? Time { get; set; }
        public long SequenceNo { get; set; }
    }
}
