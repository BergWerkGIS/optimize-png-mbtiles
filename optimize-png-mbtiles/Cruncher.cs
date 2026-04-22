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


		private CruncherSettings _cs;
		private static DateTime _dtStart;
		private string _sqliteFile;
		private string _connStr;



		public Cruncher(CruncherSettings cs) {
			_cs = cs;
			_sqliteFile = Path.GetFullPath(_cs.MbTilesPath ?? throw new ArgumentNullException(nameof(_cs.MbTilesPath)));
			_connStr = $"Data Source={_sqliteFile};Pooling=True;Cache=Shared";
		}


		public async Task Go() {

			_dtStart = DateTime.Now;

			try {

				double sizeStart = getFileSize(_sqliteFile);

				Console.WriteLine($"sqlite: {_sqliteFile}");
				Console.WriteLine(Invariant($"size: {sizeStart:0.00}GB"));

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


				using (SqliteCommand cmd = conn.CreateCommand()) {
					cmd.CommandType = CommandType.Text;

					// sqlite seems to be case insensitive by default
					cmd.CommandText = "SELECT value FROM metadata where name like 'FoRmat'";
					object? objFormat = await cmd.ExecuteScalarAsync();
					if (null == objFormat) {
						Console.WriteLine("MBTiles file does not contain format information, aborting");
						return;
					}

					string format = objFormat.ToString()?.ToLower() ?? "";
					if (
						!format.Equals("png", StringComparison.InvariantCultureIgnoreCase)
						&& !format.Equals("jpg", StringComparison.InvariantCultureIgnoreCase)
					) {
						Console.WriteLine("MBTiles file does not contain png or jpg tiles, aborting");
						return;
					}

					Console.WriteLine($"MBTiles file contains tiles in format [{format}]");
					Console.WriteLine($"getting tile ids and creating batches of size [{_cs.BatchSize}] ...");

					cmd.CommandText = "SELECT count(zoom_level) FROM tiles";
					object? tilesCount = await cmd.ExecuteScalarAsync();
					long tileCounter = 0;
					long batchCounter = 0;

					cmd.CommandText = "SELECT zoom_level, tile_column, tile_row, tile_data FROM tiles";

					List<TileData> workItem = new(_cs.BatchSize);
					using (SqliteDataReader reader = await cmd.ExecuteReaderAsync()) {

						if (!reader.HasRows) {
							Console.WriteLine("MBTiles file does not contain any tiles");
							return;
						}



						while (await reader.ReadAsync()) {

							tileCounter++;

							int z = Convert.ToInt32(reader[0]);
							long x = Convert.ToInt64(reader[1]);
							long y = Convert.ToInt64(reader[2]);

							TileData td = new() {
								z = z,
								x = x,
								y = y,
							};

							if (reader[3] is byte[] dataTmp) {
								if (dataTmp.Length < 10) {
									Console.WriteLine($"skipping tile with invalid data, TMS: {z}/{x}/{y}");
									continue;
								}
								td.original = new byte[dataTmp.Length];
								Array.Copy(dataTmp, td.original, dataTmp.Length);
							} else {
								Console.WriteLine("invalid data");
								continue;
							}


							workItem.Add(td);

							if (workItem.Count == _cs.BatchSize) {
								batchCounter++;
								//Console.WriteLine($"created batch #{batchCounter}, crunching ...");
								await CrunchTileBatch(conn, workItem, format);
								workItem = new List<TileData>(_cs.BatchSize);

								GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
								GC.WaitForPendingFinalizers();


								TimeSpan tillNow = DateTime.Now.Subtract(_dtStart);
								double tps = (double)tileCounter / (double)tillNow.TotalSeconds;
								Console.WriteLine(Invariant($"{tileCounter,8} of {tilesCount} | {tps:0.##} tps (crunch + update) | {tillNow.Hours}h {tillNow.Minutes}m {tillNow.Seconds}s"));
							}
						}
					}

					await CrunchTileBatch(conn, workItem, format);
				}



				Console.WriteLine("done creating batches, processing ...");

				DateTime dtVacStart = DateTime.Now;
				try {
					Console.WriteLine("VACUUM ....  ");
					using (SqliteConnection connectionVacuum = new(_connStr)) {
						await connectionVacuum.OpenAsync();
						using (SqliteCommand cmd = connectionVacuum.CreateCommand()) {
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

				double sizeDone = getFileSize(_sqliteFile);

				Console.WriteLine("");
				Console.WriteLine(Invariant($"SIZE    : {sizeStart:0.00}GB => {sizeDone:0.00}GB"));
				Console.WriteLine(Invariant($"VACCUMM : {spanVac.Hours}h {spanVac.Minutes}m {spanVac.Seconds}s ({dtVacStart:yyyyMMdd HHmmss} => {dtStop:yyyyMMdd HHmmss})"));
				Console.WriteLine(Invariant($"OVERALL : {spanOverall.Hours}h {spanOverall.Minutes}m {spanOverall.Seconds}s ({_dtStart:yyyyMMdd HHmmss} => {dtStop:yyyyMMdd HHmmss})"));
			} catch (Exception ex) {
				Console.WriteLine("ERROR:");
				Console.WriteLine(ex.ToString());
			} finally {
			}
		}




		private async Task CrunchTileBatch(SqliteConnection connection, List<TileData> tileIds, string format) {

			if (null == tileIds
				|| 0 == tileIds.Count
			) {
				return;
			}

			//Console.WriteLine($"crunching batch of size [{tileIds.Count}] with {_cs.Threads} threads ...");

			Parallel.ForEach(tileIds.Where(t => null != t.original), new ParallelOptions() {
				MaxDegreeOfParallelism = _cs.Threads,
			}, tileId => {
				try {

					// don't mess with the thread pool: the thread might be assigned to do other work,
					// and we don't want to mess with that by changing thread priorities.
					//Thread.CurrentThread.Priority = ThreadPriority.Lowest;

					//optimize
					// switch on the format, in case we want to support more formats in the future
					byte[]? optimized = format switch {
						"png" => ImageQuantWrapper.Process(tileId.original!, _cs.MinQuality, _cs.MaxQuality, _cs.Speed),
						"jpg" => TurboJpegWrapper.Process(tileId.original!, _cs.MaxQuality),
						_ => throw new NotSupportedException($"format [{format}] not supported"),
					};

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

			//Console.WriteLine($"done crunching batch of size [{tileIds.Count}], flushing to database ...");
			//using SqliteConnection connection = new(_connStr);
			//await connection.OpenAsync();
			using SqliteCommand command = connection.CreateCommand();
			command.Parameters.Add("@img", SqliteType.Blob);
			command.Parameters.Add("@z", SqliteType.Integer);
			command.Parameters.Add("@x", SqliteType.Integer);
			command.Parameters.Add("@y", SqliteType.Integer);

			try {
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

					//Console.WriteLine($"committing batch of size [{tileIds.Count}] ...");
					await sqliteTransaction.CommitAsync();
					//Console.WriteLine($"committed batch of size [{tileIds.Count}]");
				}

				await FlushAsync();
			} catch (Exception ex) {
				Console.WriteLine($"ERROR flushing batch of size [{tileIds.Count}] to database:");
				Console.WriteLine(ex.ToString());
			} finally {
				foreach (var td in tileIds) {
					td.original = null;
					td.optimized = null;
				}
			}
		}



		private double getFileSize(string fileName) {
			FileInfo fi = new(fileName);
			return ((double)fi.Length / 1024.0d / 1024.0d / 1024.0d);
		}


		public async Task<bool> executeCmd(string cmdSql) {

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
