using System;
using Nox.Instances.Runtime.client;
using Nox.CCK.Mods.Cores;
using Nox.CCK.Mods.Initializers;
using Nox.CCK.Utils;
using Nox.UI;
using Nox.UI.Declarative;

namespace Nox.Instances.Runtime {
	public class Client : IClientModInitializer {
		private static IClientModCoreAPI _coreAPI;

		internal static IUiAPI UiAPI
			=> _coreAPI.ModAPI
				.GetMod("ui")
				.GetInstance<IUiAPI>();

		public static T GetAsset<T>(ResourceIdentifier path) where T : UnityEngine.Object
			=> _coreAPI.AssetAPI.GetAsset<T>(path);

		private uint[] _documents = Array.Empty<uint>();

		public void OnInitializeClient(IClientModCoreAPI api) {
			_coreAPI = api;
			var documents = UiAPI?.Documents;
			if (documents != null)
				_documents = new[] {
					documents.Register(new DocumentGenerator(InstanceDocument.Create))
				};
		}

		public void OnDisposeClient() {
			foreach (var document in _documents)
				UiAPI?.Documents?.Unregister(document);
			_documents = Array.Empty<uint>();
			_coreAPI = null;
		}
	}
}
