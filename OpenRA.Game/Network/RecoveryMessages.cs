// Copyright (c) The OpenRA Developers and Contributors. GPL-3.0-or-later; see COPYING.
namespace OpenRA.Network
{
	public static class RecoveryMessages
	{
		[FluentReference]
		public const string Resume = "ipx-recovery-resume";

		[FluentReference]
		public const string RetryHint = "ipx-recovery-retry-hint";

		[FluentReference]
		public const string Checking = "ipx-recovery-checking";

		[FluentReference]
		public const string CatchingUp = "ipx-recovery-catching-up";

		[FluentReference("frame", "target")]
		public const string Progress = "ipx-recovery-progress";

		[FluentReference("player", "seconds")]
		public const string Wait = "ipx-recovery-wait";

		[FluentReference("player")]
		public const string Ai = "ipx-recovery-ai";

		[FluentReference("player")]
		public const string Return = "ipx-recovery-return";

		[FluentReference("player")]
		public const string Pause = "ipx-recovery-pause";

		[FluentReference]
		public const string Restored = "ipx-recovery-restored";

		[FluentReference("seconds")]
		public const string Rollback = "ipx-recovery-rollback";

		[FluentReference]
		public const string Failed = "ipx-recovery-failed";

		[FluentReference]
		public const string Aborted = "ipx-recovery-aborted";

		[FluentReference]
		public const string NoTicket = "ipx-recovery-no-ticket";

		[FluentReference]
		public const string OrdersTooLarge = "ipx-recovery-orders-too-large";

		[FluentReference]
		public const string Denied = "ipx-recovery-denied";
	}
}
