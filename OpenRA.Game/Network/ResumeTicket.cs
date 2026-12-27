// Copyright (c) The OpenRA Developers and Contributors. GPL-3.0-or-later; see COPYING.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using OpenRA.Server;

namespace OpenRA.Network
{
	// A ticket is local to this OS account and this game. Never put the key,
	// challenge or response in lobby data, a replay or a connection target string.
	public sealed class ResumeTicket
	{
		const int Format = 3;
		public readonly string Match;
		public readonly string Map;
		public readonly string PackageSelection;
		public readonly int Slot;
		public readonly string Host;
		public readonly int Port;
		public readonly bool Dedicated;
		public readonly string DirectoryUrl;
		readonly byte[] key;

		static string Folder => Path.Combine(Platform.SupportDir, "Recovery", "Seats");
		string Filename => Path.Combine(Folder, Guid.Parse(Match).ToString("N") + ".seat");

		internal ResumeTicket(Session.Global session, int slot, IPEndPoint endpoint, byte[] privateKey, string directoryUrl = null)
		{
			Match = session.GameUid;
			Map = session.Map;
			PackageSelection = session.PackageSelection;
			Slot = slot;
			Dedicated = session.Dedicated;
			DirectoryUrl = directoryUrl ?? string.Empty;
			Host = endpoint.Address.ToString();
			Port = endpoint.Port;
			key = privateKey;
		}

		ResumeTicket(BinaryReader reader)
		{
			if (reader.ReadInt32() != Format || reader.ReadString() != Game.EngineVersion ||
				reader.ReadString() != Game.ModData.Manifest.Id || reader.ReadString() != Game.ModData.Manifest.Metadata.Version ||
				reader.ReadInt32() != ProtocolVersion.Orders)
				throw new InvalidDataException("Stale resume ticket.");

			Match = reader.ReadString();
			Map = reader.ReadString();
			PackageSelection = reader.ReadString();
			Slot = reader.ReadInt32();
			Dedicated = reader.ReadBoolean();
			DirectoryUrl = reader.ReadString();
			Host = reader.ReadString();
			Port = reader.ReadInt32();
			key = RecoveryIO.ReadBytes(reader, reader.ReadInt32(), 512);
			RecoveryIO.RequireEnd(reader);
			if (!Guid.TryParse(Match, out _) || string.IsNullOrEmpty(Map) || Slot < 0 ||
				!IPAddress.TryParse(Host, out _) || Port < 1 || Port > 65535)
				throw new InvalidDataException("Invalid resume ticket.");

			using var signer = ECDsa.Create();
			signer.ImportPkcs8PrivateKey(key, out var consumed);
			if (consumed != key.Length || signer.KeySize != 256)
				throw new InvalidDataException("Invalid seat key.");
		}

		[DllImport("libc", EntryPoint = "chmod", SetLastError = true)]
		static extern int SetFileMode(string path, uint mode);

		static FileStream OpenPrivate(string path)
		{
			if (OperatingSystem.IsWindows())
			{
				using var identity = WindowsIdentity.GetCurrent();
				var acl = new FileSecurity();
				acl.SetAccessRuleProtection(true, false);
				acl.AddAccessRule(new FileSystemAccessRule(identity.User, FileSystemRights.FullControl, AccessControlType.Allow));
				return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None, 4096,
					FileOptions.None, acl);
			}

			var file = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
			if (SetFileMode(path, 384) == 0) // 0600
				return file;

			file.Dispose();
			throw new IOException("Cannot protect seat file.");
		}

		internal void Save()
		{
			Directory.CreateDirectory(Folder);
			var tmp = Filename + "." + Guid.NewGuid().ToString("N");
			try
			{
				using (var w = new BinaryWriter(OpenPrivate(tmp)))
				{
					w.Write(Format);
					w.Write(Game.EngineVersion);
					w.Write(Game.ModData.Manifest.Id);
					w.Write(Game.ModData.Manifest.Metadata.Version);
					w.Write(ProtocolVersion.Orders);
					w.Write(Match);
					w.Write(Map);
					w.Write(PackageSelection ?? string.Empty);
					w.Write(Slot);
					w.Write(Dedicated);
					w.Write(DirectoryUrl);
					w.Write(Host);
					w.Write(Port);
					w.Write(key.Length);
					w.Write(key);
				}

				File.Move(tmp, Filename, true);
			}
			finally
			{
				if (File.Exists(tmp))
					File.Delete(tmp);
			}
		}

		public void Forget()
		{
			try
			{
				File.Delete(Filename);
			}
			catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
			{
				Log.Write("client", "Unable to remove finished game ticket.");
			}
		}

		public static IEnumerable<ResumeTicket> Available(bool dedicated)
		{
			if (!Directory.Exists(Folder))
				yield break;

			FileInfo[] files;
			try
			{
				files = new DirectoryInfo(Folder).GetFiles("*.seat");
			}
			catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
			{
				yield break;
			}

			foreach (var file in files.OrderByDescending(f => f.LastWriteTimeUtc))
			{
				ResumeTicket ticket;
				try
				{
					if (file.Length > 73728)
						continue;

					using var reader = new BinaryReader(file.OpenRead());
					ticket = new ResumeTicket(reader);
				}
				catch (Exception e) when (e is IOException || e is InvalidDataException || e is UnauthorizedAccessException ||
					e is ArgumentException || e is FormatException || e is CryptographicException)
				{
					continue;
				}

				if (ticket.Dedicated == dedicated && ticket.Filename == file.FullName)
					yield return ticket;
			}
		}

		// Bind proofs both to the server's one-use random challenge and the exact
		// immutable seat. Neither a room password nor a display name is a seat key.
		static byte[] Challenge(string nonce, string match, string map, int slot, string packages)
		{
			return RecoveryIO.Encode(w =>
			{
				w.Write("IronPointX/seat/v2");
				w.Write(packages ?? string.Empty);
				w.Write(nonce);
				w.Write(Game.EngineVersion);
				w.Write(Game.ModData.Manifest.Id);
				w.Write(Game.ModData.Manifest.Metadata.Version);
				w.Write(ProtocolVersion.Orders);
				w.Write(match);
				w.Write(map);
				w.Write(slot);
			});
		}

		internal void Sign(HandshakeResponse response, string nonce)
		{
			using var signer = ECDsa.Create();
			signer.ImportPkcs8PrivateKey(key, out _);
			response.Match = Match;
			response.ResumeSlot = Slot;
			response.ResumeMap = Map;
			response.ResumeProof = Convert.ToBase64String(signer.SignData(Challenge(nonce, Match, Map, Slot, PackageSelection), HashAlgorithmName.SHA256));
		}

		internal static bool ValidPublicKey(string value)
		{
			if (string.IsNullOrEmpty(value) || value.Length > 256)
				return false;

			try
			{
				using var signer = ECDsa.Create();
				var bytes = Convert.FromBase64String(value);
				signer.ImportSubjectPublicKeyInfo(bytes, out var consumed);
				return consumed == bytes.Length && signer.KeySize == 256;
			}
			catch (Exception e) when (e is CryptographicException || e is FormatException || e is ArgumentException)
			{
				return false;
			}
		}

		internal static bool Verify(HandshakeResponse response, string nonce, string publicKey, Session.Global session)
		{
			if (response.Match != session.GameUid || response.ResumeMap != session.Map || response.ResumeSlot < 0 ||
				string.IsNullOrEmpty(response.ResumeProof) || response.ResumeProof.Length > 128 ||
				string.IsNullOrEmpty(publicKey) || publicKey.Length > 256)
				return false;

			try
			{
				using var signer = ECDsa.Create();
				var bytes = Convert.FromBase64String(publicKey);
				signer.ImportSubjectPublicKeyInfo(bytes, out var length);
				return length == bytes.Length && signer.KeySize == 256 && signer.VerifyData(
					Challenge(nonce, response.Match, response.ResumeMap, response.ResumeSlot, session.PackageSelection),
					Convert.FromBase64String(response.ResumeProof), HashAlgorithmName.SHA256);
			}
			catch (Exception e) when (e is CryptographicException || e is FormatException || e is ArgumentException)
			{
				return false;
			}
		}
	}
}
