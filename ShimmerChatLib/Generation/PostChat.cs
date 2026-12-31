using SharperLLM.Util;

namespace ShimmerChatLib.Generation
{
    /// <summary>
    /// 后处理节点操作对话树的薄封装：只负责把节点变换与落库封装成原子操作。
    /// 节点仍可绕过它直接操作 <see cref="PostGenerationEnv.Chat"/>，
    /// 但那样需要自己调用 <see cref="Chat.SaveMessage"/> 并维持父子/活动分支不变量。
    /// </summary>
    public static class PostChat
    {
        /// <summary>
        /// 追加一条消息到对话末尾，并落库（虚拟会话只改内存）。
        /// <paramref name="images"/> 会在写入存储前挂到消息上，保证图像引用与消息原子落库。
        /// </summary>
        public static Message Append(
            PostGenerationEnv env,
            ChatMessage message,
            string sender,
            IReadOnlyList<MessageImage>? images = null)
            => Append(env, message, sender, images, null);

        /// <summary>
        /// 追加一条消息并附带持久化 Metadata（在写入存储前一并落库，
        /// 避免“先落库再补写 Metadata”产生两次写入与中间状态）。
        /// </summary>
        public static Message Append(
            PostGenerationEnv env,
            ChatMessage message,
            string sender,
            IReadOnlyList<MessageImage>? images,
            IReadOnlyDictionary<string, object>? metadata)
        {
            var msg = new Message
            {
                sender = sender,
                timestamp = DateTime.Now,
                Metadata = metadata == null
                    ? new Dictionary<string, object>()
                    : new Dictionary<string, object>(metadata)
            };
            msg.ApplyChatMessage(message);
            var attachments = new List<MessageImage>();
            if (images is { Count: > 0 })
                attachments.AddRange(images);
            if (message.Images is { Count: > 0 })
            {
                attachments.AddRange(message.Images.Select(image =>
                    MessageImage.FromBase64(image.Base64, image.MimeType)));
            }
            msg.Images = attachments.Count > 0 ? attachments : null;

            env.Chat.AddMessage(msg);
            if (env.MessageStore is { } store)
            {
                try
                {
                    env.Chat.SaveMessage(store, msg);
                }
                catch
                {
                    // 节点先进入内存活动路径再落库；写入失败时必须撤销内存修改，
                    // 否则上层继续保存父消息时会把未持久化的子节点写进 Children，
                    // 留下重新加载时无法通过树校验的悬空引用。
                    env.Chat.RollbackAppendedMessage(msg);
                    throw;
                }
            }
            env.ChatMutated = true;
            return msg;
        }

        /// <summary>
        /// 在 anchor 之后插入一条消息。树结构由 Chat 统一维护并全量持久化，
        /// 因此这里不依赖 timestamp 决定位置。
        /// </summary>
        public static Message InsertAfter(PostGenerationEnv env, Message anchor, ChatMessage message, string sender)
        {
            var chat = env.Chat;
            var index = chat.Messages.IndexOf(anchor);
            if (index < 0)
                throw new InvalidOperationException(
                    $"Anchor message '{anchor.Id}' is not in chat '{chat.Guid}'.");

            var msg = new Message
            {
                sender = sender,
                timestamp = DateTime.Now
            };
            msg.ApplyChatMessage(message);
            if (message.Images is { Count: > 0 })
            {
                msg.Images = message.Images.Select(image =>
                    MessageImage.FromBase64(image.Base64, image.MimeType)).ToList();
            }

            if (env.MessageStore is { } store)
            {
                chat.InsertMessage(store, index + 1, msg);
            }
            else
            {
                chat.InsertMessageAtActiveIndex(index + 1, msg);
            }

            env.ChatMutated = true;
            return msg;
        }

        /// <summary>改写目标节点的完整内容，并落库。</summary>
        public static void Replace(PostGenerationEnv env, Message target, ChatMessage newVersion)
        {
            target.ApplyChatMessage(newVersion, replaceImages: newVersion.Images != null);
            if (env.MessageStore is { } store)
                env.Chat.SaveMessage(store, target);
            env.ChatMutated = true;
        }

        /// <summary>从对话与存储中删除目标消息。</summary>
        public static void Remove(PostGenerationEnv env, Message target)
        {
            env.Chat.DeleteMessage(env.MessageStore, target);

            env.ChatMutated = true;
        }
    }
}
