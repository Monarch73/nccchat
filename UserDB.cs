using System;
using System.IO;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace chat
{
	public class UserDB : IDisposable
	{
		private const string HashPrefix = "pbkdf2$";
		private const int SaltSize = 16;
		private const int HashSize = 32;
		private const int Pbkdf2Iterations = 100_000;

		public class DataStructure
		{
			public int id;
			public string username;
			public string password;
			public bool admin;
		}

		private readonly SqliteConnection connection;
		private static readonly object syncRoot = new object();
		private static UserDB instance;

		private UserDB()
		{
			string dbPath = Environment.GetEnvironmentVariable("CHAT_DB_PATH");
			if (string.IsNullOrWhiteSpace(dbPath))
			{
				dbPath = "chat.db";
			}
			else
			{
				dbPath = dbPath.Trim();
			}

			string directory = Path.GetDirectoryName(dbPath);
			if (!string.IsNullOrEmpty(directory))
			{
				Directory.CreateDirectory(directory);
			}

			string connectionString = new SqliteConnectionStringBuilder
			{
				DataSource = dbPath
			}.ToString();

			Console.WriteLine("Database path: " + Path.GetFullPath(dbPath));
			this.connection = new SqliteConnection(connectionString);
			this.connection.Open();

			using (SqliteCommand pragma = this.connection.CreateCommand())
			{
				pragma.CommandText = "PRAGMA busy_timeout = 5000;";
				pragma.ExecuteNonQuery();
			}

			CreateTables();
		}

		public static UserDB GetInstance()
		{
			lock (syncRoot)
			{
				if (instance == null)
				{
					instance = new UserDB();
				}

				return instance;
			}
		}

		private void CreateTables()
		{
			using (SqliteCommand command = this.connection.CreateCommand())
			{
				command.CommandText =
					"CREATE TABLE IF NOT EXISTS users (" +
					"id INTEGER PRIMARY KEY AUTOINCREMENT, " +
					"username TEXT UNIQUE NOT NULL, " +
					"password TEXT NOT NULL, " +
					"admin INTEGER NOT NULL DEFAULT 0)";
				command.ExecuteNonQuery();
			}
		}

		public static string HashPassword(string password)
		{
			byte[] salt = RandomNumberGenerator.GetBytes(SaltSize);
			byte[] hash = Rfc2898DeriveBytes.Pbkdf2(
				password,
				salt,
				Pbkdf2Iterations,
				HashAlgorithmName.SHA256,
				HashSize);

			return HashPrefix + Convert.ToBase64String(salt) + "$" + Convert.ToBase64String(hash);
		}

		public static bool VerifyPassword(string password, string storedPassword)
		{
			if (string.IsNullOrEmpty(storedPassword))
			{
				return false;
			}

			if (storedPassword.StartsWith(HashPrefix, StringComparison.Ordinal))
			{
				string[] parts = storedPassword.Split('$');
				if (parts.Length != 3)
				{
					return false;
				}

				try
				{
					byte[] salt = Convert.FromBase64String(parts[1]);
					byte[] expectedHash = Convert.FromBase64String(parts[2]);
					byte[] actualHash = Rfc2898DeriveBytes.Pbkdf2(
						password,
						salt,
						Pbkdf2Iterations,
						HashAlgorithmName.SHA256,
						expectedHash.Length);

					return CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
				}
				catch (FormatException)
				{
					return false;
				}
			}

			// Fallback for legacy plaintext passwords from older chat.db files
			return string.Equals(password, storedPassword, StringComparison.Ordinal);
		}

		private static bool ParseAdminFlag(object rawValue)
		{
			if (rawValue == null || rawValue == DBNull.Value)
			{
				return false;
			}

			if (rawValue is bool b)
			{
				return b;
			}

			if (rawValue is long l)
			{
				return l != 0;
			}

			if (rawValue is int i)
			{
				return i != 0;
			}

			string str = rawValue.ToString();
			if (bool.TryParse(str, out bool parsedBool))
			{
				return parsedBool;
			}

			if (long.TryParse(str, out long parsedLong))
			{
				return parsedLong != 0;
			}

			return false;
		}

		public DataStructure FindByName(string username)
		{
			lock (syncRoot)
			{
				try
				{
					using (SqliteCommand command = this.connection.CreateCommand())
					{
						command.CommandText = "SELECT id, username, password, admin FROM users WHERE username = :USERNAME LIMIT 1";
						command.Parameters.AddWithValue(":USERNAME", username);

						using (SqliteDataReader dr = command.ExecuteReader())
						{
							if (dr.Read())
							{
								return new DataStructure()
								{
									id = Convert.ToInt32(dr["id"]),
									username = dr["username"].ToString(),
									password = dr["password"].ToString(),
									admin = ParseAdminFlag(dr["admin"])
								};
							}
						}
					}

					return null;
				}
				catch (SqliteException ex)
				{
					Console.WriteLine("Database error in FindByName: " + ex.Message);
					return null;
				}
			}
		}

		public bool StoreUser(DataStructure user)
		{
			lock (syncRoot)
			{
				try
				{
					using (SqliteCommand command = this.connection.CreateCommand())
					{
						command.CommandText = "INSERT INTO users (username, password, admin) VALUES (:USERNAME, :PASSWORD, :ADMIN)";
						command.Parameters.AddWithValue(":USERNAME", user.username);
						command.Parameters.AddWithValue(":PASSWORD", user.password);
						command.Parameters.AddWithValue(":ADMIN", user.admin ? 1 : 0);

						int rows = command.ExecuteNonQuery();
						if (rows > 0)
						{
							using (SqliteCommand idCmd = this.connection.CreateCommand())
							{
								idCmd.CommandText = "SELECT last_insert_rowid()";
								object idObj = idCmd.ExecuteScalar();
								if (idObj != null && idObj != DBNull.Value)
								{
									user.id = Convert.ToInt32(idObj);
								}
							}
							return true;
						}

						return false;
					}
				}
				catch (SqliteException ex)
				{
					Console.WriteLine("Database error in StoreUser: " + ex.Message);
					return false;
				}
			}
		}

		public bool SetAdmin(int userId)
		{
			lock (syncRoot)
			{
				try
				{
					using (SqliteCommand command = this.connection.CreateCommand())
					{
						command.CommandText = "UPDATE users SET admin = :ADMIN WHERE id = :USERID";
						command.Parameters.AddWithValue(":ADMIN", 1);
						command.Parameters.AddWithValue(":USERID", userId);

						return command.ExecuteNonQuery() > 0;
					}
				}
				catch (SqliteException ex)
				{
					Console.WriteLine("Database error in SetAdmin: " + ex.Message);
					return false;
				}
			}
		}

		public void Dispose()
		{
			lock (syncRoot)
			{
				this.connection?.Dispose();
			}
		}
	}
}
