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
        // A comment to open (video comments, type 1): the thread root and
        // the comment itself; 0 when the item is not a comment.
        public long CommentOid { get; set; }
        public long CommentRoot { get; set; }
        public long CommentId { get; set; }
        public string AvatarUrl { get; set; } = "";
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
        public string AvatarUrl { get; set; } = "";
        public bool Followed { get; set; } = true;
        public int Unread { get; set; }
        public string LastText { get; set; } = "";
        public IReadOnlyList<LiveEmote> LastEmotes { get; set; } = Array.Empty<LiveEmote>();
        public DateTimeOffset? Time { get; set; }
    }

    public sealed class PrivateMessagePage
    {
        public IReadOnlyList<PrivateMessage> Messages { get; set; } = Array.Empty<PrivateMessage>();
        public bool HasMore { get; set; }
    }

    public sealed class EmotePackage
    {
        public long Id { get; set; }
        public string Name { get; set; } = "";
        public IReadOnlyList<LiveEmote> Emotes { get; set; } = Array.Empty<LiveEmote>();
    }

    public sealed class PrivateMessage
    {
        public long SenderMid { get; set; }
        public string Text { get; set; } = "";
        public DateTimeOffset? Time { get; set; }
        public long SequenceNo { get; set; }
        // Identifies the message for 撤回 (recall).
        public string MessageKey { get; set; } = "";
        // A picture message's image.
        public string ImageUrl { get; set; } = "";
        // Emote images the message itself carries (e_infos), including the
        // sender's own decoration emotes.
        public IReadOnlyList<LiveEmote> Emotes { get; set; } = Array.Empty<LiveEmote>();
    }
}
