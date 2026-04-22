using System;
using System.Collections.Generic;
using System.Data;
using Microsoft.Data.Sqlite;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using static System.FormattableString;


namespace optimizepngmbtiles {


	public class Cruncher {


		private static CruncherSettings _cs;
		private static DateTime _dtStart;
		private static long _cnter = 0;
		private static string _connectionString;


		public Cruncher(CruncherSettings cs) {
			_cs = cs;
		}


		public void Go() {

			_dtStart = DateTime.Now;

			try {

				ThreadPool.SetMinThreads(_cs.Threads, _cs.Threads);
				ThreadPool.SetMaxThreads(_cs.Threads, _cs.Threads);

				string sqliteFile = Path.GetFullPath(_cs.MbTilesPath);
				double sizeStart = getFileSize(sqliteFile);
				Console.WriteLine($"sqlite: {sqliteFile}");
				Console.WriteLine(Invariant($"size: {sizeStart:0.00}GB"));
				_connectionString = $"Data Source={sqliteFile};";

				List<List<TileData>> batches = new List<List<TileData>>();

				using (SqliteConnection conn = new SqliteConnection(_connectionString)) {
					conn.Open();

					executeCmd(conn, "PRAGMA synchronous=OFF");
					executeCmd(conn, "PRAGMA count_changes=OFF");
					executeCmd(conn, "PRAGMA journal_mode=MEMORY");
					executeCmd(conn, "PRAGMA temp_store=MEMORY");

					using (SqliteCommand cmd = conn.CreateCommand()) {
						cmd.CommandType = CommandType.Text;
						cmd.CommandText = "SELECT zoom_level, tile_column, tile_row FROM tiles";
						using (SqliteDataReader reader = cmd.ExecuteReader()) {
							if (!reader.HasRows) {
								Console.WriteLine("MBTiles file does not contain any tiles");
								return;
							}
							List<TileData> workItem = new List<TileData>(_cs.BatchSize);
							while (reader.Read()) {
								int z = Convert.ToInt32(reader[0]);
								long x = Convert.ToInt64(reader[1]);
								long y = Convert.ToInt64(reader[2]);

								TileData td = new TileData {
									z = z,
									x = x,
									y = y,
								};

								workItem.Add(td);

								if (workItem.Count == _cs.BatchSize) {
									batches.Add(workItem);
									workItem = new List<TileData>(_cs.BatchSize);
								}
							}

							if (workItem.Count > 0) {
								batches.Add(workItem);
							}
						}
					}
				}

				Console.WriteLine($"Total batches to process: {batches.Count}");

				int completedBatches = 0;
				object lockObj = new object();

				foreach (List<TileData> workItem in batches) {
					ThreadPool.QueueUserWorkItem(state => {
						crunchTile(state);
						lock (lockObj) {
							completedBatches++;
						}
					}, new List<TileData>(workItem));
				}

				while (true) {
					lock (lockObj) {
						if (completedBatches >= batches.Count) {
							break;
						}
					}
					Thread.Sleep(1000);
				}

				Console.WriteLine($"cnter:{_cnter} CompletedBatches:{completedBatches}");

				using (SqliteConnection vacuumConn = new SqliteConnection(_connectionString)) {
					vacuumConn.Open();

					DateTime dtVacStart = DateTime.Now;
					try {
						Console.WriteLine("VACUUM ....  ");
						using (SqliteCommand cmd = vacuumConn.CreateCommand()) {
							cmd.CommandType = CommandType.Text;
							cmd.CommandText = "VACUUM;";
							cmd.ExecuteNonQuery();
						}
					}
					catch (Exception ex) {
						Console.WriteLine("Error compressing database:");
						Console.WriteLine(ex.ToString());
					}

					DateTime dtStop = DateTime.Now;
					TimeSpan spanOverall = dtStop.Subtract(_dtStart);
					TimeSpan spanVac = dtStop.Subtract(dtVacStart);

					double sizeDone = getFileSize(sqliteFile);

					Console.WriteLine("");
					Console.WriteLine(Invariant($"SIZE    : {sizeStart:0.00}GB => {sizeDone:0.00}GB"));
					Console.WriteLine(Invariant($"VACCUMM : {spanVac.Hours}h {spanVac.Minutes}m {spanVac.Seconds}s ({dtVacStart:yyyyMMdd HHmmss} => {dtStop:yyyyMMdd HHmmss})"));
					Console.WriteLine(Invariant($"OVERALL : {spanOverall.Hours}h {spanOverall.Minutes}m {spanOverall.Seconds}s ({_dtStart:yyyyMMdd HHmmss} => {dtStop:yyyyMMdd HHmmss})"));
				}
				}
				catch (Exception ex) {
					Console.WriteLine("ERROR:");
					Console.WriteLine(ex.ToString());
				}
			}




		private static void crunchTile(object paramData) {

			Thread.CurrentThread.Priority = ThreadPriority.Lowest;

			List<TileData> tiles = paramData as List<TileData>;
			if (null == tiles) { return; }

			using (SqliteConnection conn = new SqliteConnection(_connectionString)) {
				conn.Open();

				foreach (TileData tile in tiles) {

					string debugQuery = $"SELECT * FROM TILES WHERE zoom_level={tile.z} AND tile_column={tile.x} and tile_row={tile.y}";

					try {
						byte[] data = null;
						using (SqliteCommand cmd = conn.CreateCommand()) {
							cmd.CommandType = CommandType.Text;
							cmd.CommandText = $"SELECT tile_data FROM tiles WHERE zoom_level={tile.z} AND tile_column={tile.x} and tile_row={tile.y}";
							using (SqliteDataReader reader = cmd.ExecuteReader()) {
								if (!reader.HasRows) { Console.WriteLine("no data"); return; }
								if (!reader.Read()) { return; }
								data = (byte[])reader[0];
							}
						}

						byte[] optimized = PngQuantOptimizer.Process(data, _cs.MinQuality, _cs.MaxQuality, _cs.Speed);
						if (null == optimized) {
							Console.WriteLine($"optimization failed, TMS: {debugQuery}");
							continue;
						}

						using (SqliteCommand cmdUpdate = conn.CreateCommand()) {
							cmdUpdate.CommandType = CommandType.Text;
							cmdUpdate.CommandText = $"UPDATE tiles SET tile_data=@img WHERE zoom_level={tile.z} AND tile_column={tile.x} and tile_row={tile.y}";
							cmdUpdate.Parameters.AddWithValue("@img", optimized);
							int rowsAffected = cmdUpdate.ExecuteNonQuery();
							if (1 != rowsAffected) {
								Console.WriteLine($"rowsAffected != 1: {debugQuery}");
								continue;
							}
						}

						long cnter = Interlocked.Increment(ref _cnter);

						if (0 == cnter % 5000) {
							DateTime dtCurrent = DateTime.Now;
							TimeSpan elapsed = dtCurrent.Subtract(_dtStart);
							double tps = ((double)cnter) / elapsed.TotalSeconds;
							Console.WriteLine(Invariant($"{cnter,6} {elapsed.Hours,2}h {elapsed.Minutes,2}m {elapsed.Seconds,2}s {tps,7:0.0} tiles/second"));
						}
					}
					catch (Exception ex) {
						Console.WriteLine($"ERROR processing tile {tile}:{Environment.NewLine}{ex.ToString()}");
					}
				}
			}
		}


		private double getFileSize(string fileName) {
			FileInfo fi = new FileInfo(fileName);
			return ((double)fi.Length / 1024.0d / 1024.0d / 1024.0d);
		}


		public static bool executeCmd(SqliteConnection conn, string cmdSql) {

			try {

				using (SqliteCommand cmd = conn.CreateCommand()) {

					cmd.CommandType = CommandType.Text;
					cmd.CommandText = cmdSql.ToString();

					int rowsAffected = cmd.ExecuteNonQuery();
				}

				return true;
			}
			catch (Exception ex) {
				Console.WriteLine($"ERROR executing database command:{Environment.NewLine}{cmdSql}{Environment.NewLine}{ex}");
				return false;
			}
		}








	}
}
