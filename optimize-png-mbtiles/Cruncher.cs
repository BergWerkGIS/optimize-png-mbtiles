using ImageQuant;

using Microsoft.Data.Sqlite;

using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using static System.FormattableString;
using static System.Runtime.InteropServices.JavaScript.JSType;


namespace optimizepngmbtiles {


	public class Cruncher {


		private static CruncherSettings _cs;
		private static DateTime _dtStart;
		private static long _cnter = 0;
		//private static SqliteConnection _conn;
		private static string _connStr;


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
				_connStr = $"Data Source={sqliteFile};Pooling=True;Cache=Shared";
				using SqliteConnection conn = new(_connStr);
				await conn.OpenAsync();

				bool pragmaOk = await executeCmd("""
					PRAGMA synchronous=OFF;
					PRAGMA count_changes=OFF;
					PRAGMA journal_mode=MEMORY;
					PRAGMA temp_store=MEMORY;
					PRAGMA cache_size=-1280000;
					PRAGMA mmap_size=268435456
					"""
				);

				if (!pragmaOk) {
					Console.Write("failed to set pragmas");
					return;
				}

				List<List<TileData>> batches = [];

				Console.WriteLine($"getting tile ids and creating batches of size [{_cs.BatchSize}] ...");

				using (SqliteCommand cmd = conn.CreateCommand()) {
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

				Console.WriteLine("done creating batches, processing ...");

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
					using (SqliteConnection connectionVacuum = new(_connStr)) {
						await connectionVacuum.OpenAsync();
						using (SqliteCommand cmd = conn.CreateCommand()) {
							cmd.CommandType = CommandType.Text;
							cmd.CommandText = "VACUUM;";
							cmd.ExecuteNonQuery();
						}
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
				//if (null != _conn) {
				//	_conn.Close();
				//	_conn.Dispose();
				//	_conn = null;
				//}
			}
		}




		private static async Task crunchTileBatch(object paramData) {

			Thread.CurrentThread.Priority = ThreadPriority.Lowest;

			if (paramData is not List<TileData> tileIds) {
				Console.WriteLine("invalid batch data");
				return;
			}

			if (null == tileIds) {
				return;
			}

			foreach (TileData tileId in tileIds) {

				// debug message in case of error
				string debugQuery = $"SELECT * FROM TILES WHERE zoom_level={tileId.z} AND tile_column={tileId.x} and tile_row={tileId.y}";

				try {
					byte[]? data = null;
					using (SqliteConnection conn = new(_connStr)) {
						await conn.OpenAsync();
						using (SqliteCommand cmd = conn.CreateCommand()) {
							cmd.CommandType = CommandType.Text;
							cmd.CommandText = $"SELECT tile_data FROM tiles WHERE zoom_level={tileId.z} AND tile_column={tileId.x} and tile_row={tileId.y}";
							using (SqliteDataReader reader = await cmd.ExecuteReaderAsync()) {
								if (!reader.HasRows) { Console.WriteLine("no data"); return; }
								if (!reader.Read()) { return; }
								if (reader[0] is byte[] dataTmp) {
									data = new byte[dataTmp.Length];
									Array.Copy(dataTmp, data, dataTmp.Length);
									tileId.original = data;
								} else {
									Console.WriteLine("invalid data");
									continue;
								}
							}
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


			Parallel.ForEach(tileIds.Where(t => null != t.original), new ParallelOptions() {
				MaxDegreeOfParallelism = _cs.Threads,
			}, tileId => {
				try {

					//optimize
					byte[] optimized = ImageQuantWrapper.Process(tileId.original!, _cs.MinQuality, _cs.MaxQuality, _cs.Speed);
					if (null == optimized) {
						Console.WriteLine($"optimization failed, TMS: {tileId}");
						return;
					}

					tileId.optimized = optimized;
				} catch (Exception ex) {
					string msg = $"""
						ERROR optimizing tile [{tileId}]:
						{ex}
						"""
					;
					Console.WriteLine(msg);
				}
			});


			using SqliteConnection connection = new(_connStr);
			await connection.OpenAsync();
			using SqliteCommand command = connection.CreateCommand();
			command.Parameters.Add("@img", SqliteType.Blob);
			command.Parameters.Add("@z", SqliteType.Integer);
			command.Parameters.Add("@x", SqliteType.Integer);
			command.Parameters.Add("@y", SqliteType.Integer);

			async Task FlushAsync() {

				using SqliteTransaction sqliteTransaction = connection.BeginTransaction();
				command.Transaction = sqliteTransaction;

				foreach (TileData tileData in tileIds.Where(t => null != t.optimized)) {
					command.CommandText = $"UPDATE tiles SET tile_data=@img WHERE zoom_level=@z AND tile_column=@x and tile_row=@y";
					command.Parameters["@img"].Value = tileData.optimized;
					command.Parameters["@z"].Value = tileData.z;
					command.Parameters["@x"].Value = tileData.x;
					command.Parameters["@y"].Value = tileData.y;
					int rowsAffected = await command.ExecuteNonQueryAsync();
					if (1 != rowsAffected) {
						Console.WriteLine($"rowsAffected != 1, flushing: {tileData}");
						continue;
					}
				}
				await sqliteTransaction.CommitAsync();
			}

			await FlushAsync();
		}



		private double getFileSize(string fileName) {
			FileInfo fi = new(fileName);
			return ((double)fi.Length / 1024.0d / 1024.0d / 1024.0d);
		}


		public static async Task<bool> executeCmd(string cmdSql) {

			try {

				using (SqliteConnection conn = new(_connStr)) {
					await conn.OpenAsync();
					using (SqliteCommand cmd = conn.CreateCommand()) {

						cmd.CommandType = CommandType.Text;
						cmd.CommandText = cmdSql.ToString();

						int rowsAffected = await cmd.ExecuteNonQueryAsync();
					}
				}

				return true;
			} catch (Exception ex) {
				Console.WriteLine($"ERROR executing database command:{Environment.NewLine}{cmdSql}{Environment.NewLine}{ex}");
				return false;
			}
		}








	}
}
