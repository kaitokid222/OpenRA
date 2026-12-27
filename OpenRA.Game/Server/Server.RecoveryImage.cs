// Copyright (c) The OpenRA Developers and Contributors. GPL-3.0-or-later; see COPYING.
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using OpenRA.Network;

namespace OpenRA.Server
{
	public sealed partial class Server
	{
		internal sealed partial class RecoveryMatch
		{
			// Only one source is allowed to supply a candidate: the
			// specific peer asked at a jointly confirmed boundary. Uploads are
			// optional: loss cannot block orders or extend a reconnect deadline.
			sealed class ImageRequest
			{
				public readonly Connection Peer;
				public readonly int Frame;
				public readonly byte[] Seal;
				public readonly long Started = Game.RunTime;
				public byte[] Bytes;
				public int Position;
				public Task<bool> Validation;

				public ImageRequest(Connection peer, int frame, byte[] seal)
				{
					Peer = peer;
					Frame = frame;
					Seal = seal;
				}
			}

			ImageRequest candidate;

			void RequestImage(int frame, byte[] seal)
			{
				if (candidate != null || roster.Ended || !journal.Agreed(frame))
					return;

				var peer = Live.Where(c => roster.Get(c.PlayerIndex).Combatant)
					.OrderBy(c => c.LastPing).ThenBy(c => c.PlayerIndex).FirstOrDefault();
				if (peer == null)
					return;

				candidate = new ImageRequest(peer, frame, seal);
				Send(peer, RecoveryWire.Packet(RecoveryOp.RequestImage, epoch, 0, w => w.Write(frame)));
			}

			void ReceiveImage(Connection peer, BinaryReader reader)
			{
				var request = candidate;
				if (request == null || request.Peer != peer || request.Validation != null || reader.ReadInt32() != request.Frame)
					return;

				var length = reader.ReadInt32();
				var position = reader.ReadInt32();
				if (length <= 0 || length > RecoveryImage.MaxPackedBytes || position != request.Position ||
					position >= length || (request.Bytes != null && request.Bytes.Length != length))
				{
					candidate = null;
					return;
				}

				request.Bytes ??= new byte[length];
				var size = Math.Min(RecoveryWire.ImageBlockSize, length - position);
				var block = RecoveryIO.ReadBytes(reader, size, RecoveryWire.ImageBlockSize);
				RecoveryIO.RequireEnd(reader);
				block.CopyTo(request.Bytes, position);
				request.Position += size;
				if (request.Position == length)
				{
					var image = new RecoveryImage(request.Frame, request.Bytes);
					request.Validation = Task.Run(() => image.Matches(request.Seal));
				}
			}

			void UpdateImage(long now)
			{
				var request = candidate;
				if (request == null)
					return;

				if (request.Validation?.IsCompletedSuccessfully == true && request.Validation.Result)
				{
					journal.AttachValidated(new RecoveryImage(request.Frame, request.Bytes));
					Log.WriteRecovery($"Confirmed image {request.Frame}, {request.Bytes.Length} bytes, {now - request.Started}ms.");
					candidate = null;
				}
				else if (request.Validation?.IsCompleted == true || now - request.Started >= 25000 || !server.Conns.Contains(request.Peer))
				{
					Log.WriteRecovery($"Skipped image {request.Frame}. Full input history retained.");
					candidate = null;
				}
			}
		}
	}
}
