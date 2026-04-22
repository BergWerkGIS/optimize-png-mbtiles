using ImageQuant;

using Microsoft.Data.Sqlite;

using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using static System.FormattableString;


namespace optimizepngmbtiles {


	public class Cruncher {


		private static CruncherSettings _cs;
		private static DateTime _dtStart;
		private static long _cnter = 0;
		private static SqliteConnection _conn;


		public Cruncher(CruncherSettings cs) {
			_cs = cs;
		}


		public async Task Go() {

			_dtStart = DateTime.Now;

			try {

				ThreadPool.SetMinThreads(_cs.Threads, _cs.Threads);
				ThreadPool.SetMaxThreads(_cs.Threads, _cs.Threads);

				string sqliteFile = Path.GetFullPath(_cs.MbTilesPath);
				double sizeStart = getFileSize(sqliteFile);
				Console.WriteLine($"sqlite: {sqliteFile}");
				Console.WriteLine(Invariant($"size: {sizeStart:0.00}GB"));
				string connStr = $"Data Source={sqliteFile};Pooling=True;Cache=Shared";
				_conn = new SqliteConnection(connStr);
				await _conn.OpenAsync();

				executeCmd("PRAGMA synchronous=OFF");
				executeCmd("PRAGMA count_changes=OFF");
				executeCmd("PRAGMA journal_mode=MEMORY");
				executeCmd("PRAGMA temp_store=MEMORY");
				executeCmd("PRAGMA cache_size=-1280000");

				List<List<TileData>> batches = [];

				using (SqliteCommand cmd = _conn.CreateCommand()) {
					cmd.CommandType = CommandType.Text;
					//cmd.CommandText = "SELECT zoom_level, tile_column, tile_row, tile_data FROM tiles where zoom_level";
					cmd.CommandText = "SELECT zoom_level, tile_column, tile_row FROM tiles where zoom_level";
					using (SqliteDataReader reader = await cmd.ExecuteReaderAsync()) {
						if (!reader.HasRows) {
							Console.WriteLine("MBTiles file does not contain any tiles");
							return;
						}
						List<TileData> workItem = new(_cs.BatchSize);
						while (await reader.ReadAsync()) {
							int z = Convert.ToInt32(reader[0]);
							long x = Convert.ToInt64(reader[1]);
							long y = Convert.ToInt64(reader[2]);

							TileData td = new() {
								z = z,
								x = x,
								y = y,
							};

							workItem.Add(td);

							/////////////////////
							///////////////////////
							///////////////
							/// TODO: last batch might get lost
							/////////////////////
							/////////////////////
							/////////////////////
							/////////////////////

							if (workItem.Count == _cs.BatchSize) {
								batches.Add(workItem);
								workItem = new List<TileData>(_cs.BatchSize);
							}
						}
					}
				}


				//foreach (List<TileData> workItem in batches) {
				//	ThreadPool.QueueUserWorkItem((crunchTileBatch, new List<TileData>(workItem));
				//}

				//while (ThreadPool.PendingWorkItemCount > 0) {
				//	await Task.Delay(1000);
				//}

				ParallelOptions parallelOptions = new() {
					MaxDegreeOfParallelism = _cs.Threads,
				};

				await Parallel.ForEachAsync(batches, parallelOptions, async (workItem, ct) => {
					await crunchTileBatch(workItem);
				});


				Console.WriteLine($"cnter:{_cnter} CompletedWorkItemCount:{ThreadPool.CompletedWorkItemCount}");


				DateTime dtVacStart = DateTime.Now;
				try {
					Console.WriteLine("VACUUM ....  ");
					using (SqliteCommand cmd = _conn.CreateCommand()) {
						cmd.CommandType = CommandType.Text;
						cmd.CommandText = "VACUUM;";
						cmd.ExecuteNonQuery();
					}
				} catch (Exception ex) {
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
			} catch (Exception ex) {
				Console.WriteLine("ERROR:");
				Console.WriteLine(ex.ToString());
			} finally {
				if (null != _conn) {
					_conn.Close();
					_conn.Dispose();
					_conn = null;
				}
			}
		}




		private static async Task crunchTileBatch(object paramData) {

			Thread.CurrentThread.Priority = ThreadPriority.Lowest;

			List<TileData> tileIds = paramData as List<TileData>;
			if (null == tileIds) { return; }

			foreach (TileData tileId in tileIds) {

				// debug message in case of error
				string debugQuery = $"SELECT * FROM TILES WHERE zoom_level={tileId.z} AND tile_column={tileId.x} and tile_row={tileId.y}";

				try {
					byte[] data = null;
					using (SqliteCommand cmd = _conn.CreateCommand()) {
						cmd.CommandType = CommandType.Text;
						cmd.CommandText = $"SELECT tile_data FROM tiles WHERE zoom_level={tileId.z} AND tile_column={tileId.x} and tile_row={tileId.y}";
						using (SqliteDataReader reader = await cmd.ExecuteReaderAsync()) {
							if (!reader.HasRows) { Console.WriteLine("no data"); return; }
							if (!reader.Read()) { return; }
							if (reader[0] is byte[] dataTmp) {
								data = new byte[dataTmp.Length];
								Array.Copy(dataTmp, data, dataTmp.Length);
							} else {
								Console.WriteLine("invalid data");
								continue;
							}
						}
					}


					//optimize
					byte[] optimized = ImageQuantWrapper.Process(data, _cs.MinQuality, _cs.MaxQuality, _cs.Speed);
					if (null == optimized) {
						Console.WriteLine($"optimization failed, TMS: {debugQuery}");
						continue;
					}

					// write 
					using (SqliteCommand cmdUpdate = _conn.CreateCommand()) {
						cmdUpdate.CommandType = CommandType.Text;
						cmdUpdate.CommandText = $"UPDATE tiles SET tile_data=@img WHERE zoom_level={tileId.z} AND tile_column={tileId.x} and tile_row={tileId.y}";
						cmdUpdate.Parameters.AddWithValue("@img", optimized);
						int rowsAffected = await cmdUpdate.ExecuteNonQueryAsync();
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
						//Console.WriteLine($"{Environment.NewLine}{cnter} {_dtStart:yyyyMMdd HHmmss} => {dtCurrent:yyyyMMdd HHmmss} {elapsed.Hours}h {elapsed.Minutes}m {elapsed.Seconds}s");
						Console.WriteLine(Invariant($"{cnter,6} {elapsed.Hours,2}h {elapsed.Minutes,2}m {elapsed.Seconds,2}s {tps,7:0.0} tiles/second   batches left:{ThreadPool.PendingWorkItemCount}"));
					}
				} catch (Exception ex) {
					string msg = $"""
						ERROR processing tile [{tileId}]:
						{ex}
						"""
					;
					Console.WriteLine(msg);
				}
			}
		}


		private double getFileSize(string fileName) {
			FileInfo fi = new(fileName);
			return ((double)fi.Length / 1024.0d / 1024.0d / 1024.0d);
		}


		public static bool executeCmd(string cmdSql) {

			try {

				using (SqliteCommand cmd = _conn.CreateCommand()) {

					cmd.CommandType = CommandType.Text;
					cmd.CommandText = cmdSql.ToString();

					int rowsAffected = cmd.ExecuteNonQuery();
				}

				return true;
			} catch (Exception ex) {
				Console.WriteLine($"ERROR executing database command:{Environment.NewLine}{cmdSql}{Environment.NewLine}{ex}");
				return false;
			}
		}








	}
}
